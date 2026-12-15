using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pharmacy.Core.DTOs;
using Pharmacy.Core.Exceptions;
using Pharmacy.Core.Rules;
using Pharmacy.Infrastructure.Data;
using Pharmacy.Infrastructure.Repositories;
using Pharmacy.Infrastructure.Services;

// This executable creates a new database on a dedicated loopback test server only.
// It never reads application configuration or touches an existing application database.
const string server = "Host=127.0.0.1;Port=55439;Username=pharmacy_test;Database=postgres;Timeout=5";
var databaseName = "pharmacy_checks_" + Guid.NewGuid().ToString("N");
await using (var connection = new NpgsqlConnection(server))
{
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand("CREATE DATABASE " + databaseName, connection);
    await command.ExecuteNonQueryAsync();
}
var connectionString = new NpgsqlConnectionStringBuilder(server) { Database = databaseName }.ConnectionString;
var userId = Guid.NewGuid();
var supplierId = Guid.NewGuid();
var productId = Guid.NewGuid();
var batchId = Guid.NewGuid();
var expiry = new DateTime(2035, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var checks = 0;

PharmacyDbContext Open()
{
    return new PharmacyDbContext(new DbContextOptionsBuilder<PharmacyDbContext>().UseNpgsql(connectionString).Options);
}

OrderService Orders(PharmacyDbContext context)
{
    return new OrderService(context, new OrderRepository(context), new ProductRepository(context),
        new CustomerRepository(context), NullLogger<OrderService>.Instance, new NoHttp(), new ConfigurationBuilder().Build());
}

void Check(bool value, string name)
{
    if (!value)
    {
        throw new Exception("FAIL " + name);
    }
    checks++;
    Console.WriteLine("PASS " + name);
}

async Task Reject<T>(Func<Task> action, string name) where T : Exception
{
    try
    {
        await action();
    }
    catch (T)
    {
        Check(true, name);
        return;
    }
    throw new Exception("Expected " + typeof(T).Name + ": " + name);
}

await using (var context = Open())
{
    // Create the legacy schema, add an existing lot, then exercise the forward migration.
    await context.GetService<IMigrator>().MigrateAsync("20260717233539_AddGuestInfoToOrder");
    var now = DateTime.UtcNow;
    var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("local-test-only")));
    await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO users (id,username,password_hash,full_name,role,created_at) VALUES ({userId},{"test"},{hash},{"Test"},{"Admin"},{now})");
    await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO suppliers (id,name,created_at) VALUES ({supplierId},{"Test"},{now})");
    await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO products (id,supplier_id,name,unit,import_price,selling_price,min_stock_level,prescription_required,created_at,updated_at) VALUES ({productId},{supplierId},{"Test medicine"},{"Tablet"},{2m},{12m},{5},{false},{now},{now})");
    await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO product_batches (id,product_id,batch_number,expiration_date,current_quantity,created_at) VALUES ({batchId},{productId},{"LEGACY"},{expiry},{20},{now})");
    await context.Database.MigrateAsync();
    var batch = await context.ProductBatches.SingleAsync();
    Check(batch.CurrentQuantity == 20 && batch.UnitCost == 2, "Migration preserves legacy quantities and snapshots unit cost");
    Check(await context.StockMovements.CountAsync(x => x.Type == "Opening" && x.Quantity == 20) == 1,
        "Migration records one explicit opening balance");
    context.ProductUnitConversions.Add(new Pharmacy.Core.Entities.ProductUnitConversion
    {
        Id = Guid.NewGuid(),
        ProductId = productId,
        UnitName = "Box",
        ConversionValue = 10,
        SellingPrice = 90
    });
    await context.SaveChangesAsync();
}

var receipt = new CreateBatchRequest { RequestId = Guid.NewGuid(), BatchNumber = "LEGACY", ExpirationDate = expiry, Quantity = 30, ImportPrice = 4 };
async Task Receive()
{
    await using var context = Open();
    await new InventoryService(context).ReceiveAsync(productId, receipt, userId);
}
await Task.WhenAll(Receive(), Receive());
await using (var context = Open())
{
    var batch = await context.ProductBatches.SingleAsync();
    Check(batch.CurrentQuantity == 50 && batch.UnitCost == 3.2m, "Concurrent receipt retry adds stock once and keeps one lot");
    Check(await context.StockMovements.CountAsync(x => x.Type == "Receipt") == 1, "Receipt is idempotent");
}

var checkout = new CheckoutOrderRequest
{
    RequestId = Guid.NewGuid(),
    PaymentMethod = "Cash",
    DiscountAmount = 20,
    Items = new() { new() { ProductId = productId, Quantity = 2, SoldUnit = "Box" } }
};
Guid orderId;
await using (var context = Open())
{
    var order = await Orders(context).CheckoutAsync(userId, checkout);
    orderId = order.Id;
    Check(order.TotalAmount == 160 && order.Details.Single().CostPrice == 32, "Checkout snapshots selected unit price and actual lot cost");
}
await using (var context = Open())
{
    var repeated = await Orders(context).CheckoutAsync(userId, checkout);
    Check(repeated.Id == orderId && await context.ProductBatches.Select(x => x.CurrentQuantity).SingleAsync() == 30,
        "Checkout retry returns original order without deducting stock again");
}
async Task<Guid?> CompetingCheckout()
{
    await using var context = Open();
    try
    {
        var result = await Orders(context).CheckoutAsync(userId, new CheckoutOrderRequest
        {
            RequestId = Guid.NewGuid(), PaymentMethod = "Cash",
            Items = new() { new() { ProductId = productId, Quantity = 20 } }
        });
        return result.Id;
    }
    catch (InsufficientStockException)
    {
        return null;
    }
}
var competing = await Task.WhenAll(CompetingCheckout(), CompetingCheckout());
Check(competing.Count(x => x.HasValue) == 1, "Concurrent sales cannot oversell the remaining lot");
var competingId = competing.Single(x => x.HasValue)!.Value;

Guid detailId;
await using (var context = Open())
{
    detailId = await context.OrderDetails.Where(x => x.OrderId == orderId).Select(x => x.Id).SingleAsync();
}
var returned = new ReturnOrderRequest
{
    RequestId = Guid.NewGuid(), Reason = "Customer returned one box",
    Items = new() { new() { OrderDetailId = detailId, Quantity = 1, Restock = true } }
};
await using (var context = Open())
{
    var result = await Orders(context).ReturnOrderAsync(orderId, returned, userId);
    Check(result.Status == "PartiallyReturned" && result.RefundedAmount == 80, "Partial return refunds discounted amount and marks state");
    Check(await context.ProductBatches.Select(x => x.CurrentQuantity).SingleAsync() == 20, "Return restores base units to the original lot");
}
await using (var context = Open())
{
    await Orders(context).ReturnOrderAsync(orderId, returned, userId);
    Check(await context.ProductBatches.Select(x => x.CurrentQuantity).SingleAsync() == 20, "Return retry is idempotent");
}
await using (var context = Open())
{
    var result = await Orders(context).ReturnOrderAsync(orderId, new ReturnOrderRequest
    {
        RequestId = Guid.NewGuid(), Reason = "Damaged returned box",
        Items = new() { new() { OrderDetailId = detailId, Quantity = 1, Restock = false } }
    }, userId);
    Check(result.Status == "Returned" && result.RefundedAmount == 160, "Final return refunds the exact remaining discounted amount");
    Check(await context.ProductBatches.Select(x => x.CurrentQuantity).SingleAsync() == 20, "Damaged returns do not increase sellable stock");
}
await using (var context = Open())
{
    await Reject<PharmacyValidationException>(() => Orders(context).ReturnOrderAsync(orderId, NewReturnRequest(), userId), "Cannot return more than was sold");
}
ReturnOrderRequest NewReturnRequest()
{
    return new ReturnOrderRequest
    {
        RequestId = Guid.NewGuid(), Reason = "Excess return",
        Items = new() { new() { OrderDetailId = detailId, Quantity = 1 } }
    };
}
async Task<bool> Cancel()
{
    await using var context = Open();
    try
    {
        await Orders(context).CancelOrderAsync(competingId, "Entry mistake", userId);
        return true;
    }
    catch (PharmacyValidationException)
    {
        return false;
    }
}
var cancellations = await Task.WhenAll(Cancel(), Cancel());
Check(cancellations.Count(x => x) == 1, "Concurrent cancellation restores stock once");
await using (var context = Open())
{
    var service = new InventoryService(context);
    await service.AdjustAsync(batchId, new StockAdjustmentRequest { Quantity = 42, ExpectedQuantity = 40, Reason = "Physical stock count" }, userId);
    Check(await context.ProductBatches.Select(x => x.CurrentQuantity).SingleAsync() == 42, "Count adjustment updates stock and writes a movement");
}
await using (var context = Open())
{
    await Reject<InsufficientStockException>(() => new InventoryService(context).AdjustAsync(batchId,
        new StockAdjustmentRequest { Quantity = 42, ExpectedQuantity = 40, Reason = "Stale count" }, userId), "Stale count cannot overwrite concurrent stock changes");
}
await using (var context = Open())
{
    var service = new InventoryService(context);
    var report = await service.GetReportAsync(BusinessDate.Today, BusinessDate.Today);
    var row = report.Items.Single();
    Check(row.OpeningQuantity + row.ReceivedQuantity - row.SoldQuantity + row.ReturnedQuantity + row.AdjustedQuantity == row.ClosingQuantity,
        "Stock report reconciles opening + receipts - sales + returns + adjustments");
    Check(row.ClosingQuantity == 42 && row.ClosingValue == 134.4m, "Report closing quantity and value match the actual stock journal");
    Check(row.RevenueAmount == 0 && row.CostAmount == 32, "Report includes refunds and retains damaged-goods cost");
    var summary = await new ReportService(new OrderRepository(context)).GetRevenueAndProfitReportAsync(BusinessDate.Today, BusinessDate.Today);
    Check(summary.TotalRevenue == 0 && summary.TotalCost == 32, "Dashboard summary subtracts refunds and retains damaged-goods cost");
    var oldDate = DateTime.SpecifyKind(BusinessDate.Today.AddDays(-10), DateTimeKind.Utc);
    var oldOrder = new Pharmacy.Core.Entities.Order
    {
        Id = Guid.NewGuid(), OrderCode = "LEGACY-001", UserId = userId, CreatedAt = oldDate,
        TotalAmount = 180, DiscountAmount = 60, PaymentMethod = "Cash", Status = "Completed"
    };
    oldOrder.Details.Add(new Pharmacy.Core.Entities.OrderDetail
    {
        Id = Guid.NewGuid(), ProductId = productId, BatchId = batchId,
        Quantity = 2, ConversionValue = 10, UnitPrice = 120, CostPrice = 20, Subtotal = 240
    });
    context.Orders.Add(oldOrder);
    await context.SaveChangesAsync();
    var oldReport = await service.GetReportAsync(oldDate, oldDate);
    var oldRow = oldReport.Items.Single();
    Check(oldReport.HasLegacyPeriod && oldRow.SoldQuantity == 20 && oldRow.RevenueAmount == 180 && oldRow.CostAmount == 40,
        "Historical report uses legacy order details and discounted revenue");
    Check(oldRow.OpeningQuantity == null && oldRow.ReceivedQuantity == null && oldRow.ClosingQuantity == null && oldRow.ClosingValue == null,
        "Historical report leaves missing stock values unknown");
    var mixed = await service.GetReportAsync(oldDate, BusinessDate.Today);
    var mixedRow = mixed.Items.Single();
    Check(mixed.HasLegacyPeriod && mixedRow.SoldQuantity == 60 && mixedRow.RevenueAmount == 180 && mixedRow.ClosingQuantity == 42 && mixedRow.OpeningQuantity == null,
        "Mixed-period report combines old sales and new journal without duplicating stock");
    var sameDayOrder = new Pharmacy.Core.Entities.Order
    {
        Id = Guid.NewGuid(),
        OrderCode = "LEGACY-SAME-DAY",
        UserId = userId,
        CreatedAt = report.CoverageStart!.Value.AddTicks(-1),
        TotalAmount = 12,
        PaymentMethod = "Cash"
    };
    sameDayOrder.Details.Add(new Pharmacy.Core.Entities.OrderDetail
    {
        Id = Guid.NewGuid(),
        ProductId = productId,
        BatchId = batchId,
        Quantity = 1,
        ConversionValue = 1,
        UnitPrice = 12,
        CostPrice = 2,
        Subtotal = 12
    });
    context.Orders.Add(sameDayOrder);
    await context.SaveChangesAsync();
    var sameDay = await service.GetReportAsync(BusinessDate.Today, BusinessDate.Today);
    Check(sameDay.HasLegacyPeriod && sameDay.Items.Single().SoldQuantity == 41 && sameDay.Items.Single().ClosingQuantity == 42,
        "Cutover-day report includes earlier legacy sales exactly once");
    sameDayOrder.Status = "Cancelled";
    await context.SaveChangesAsync();
    var cancelledLegacy = await service.GetReportAsync(BusinessDate.Today, BusinessDate.Today);
    Check(!cancelledLegacy.HasLegacyPeriod && cancelledLegacy.Items.Single().SoldQuantity == 40,
        "Legacy cancellations without a cancellation timestamp stay excluded");
    Check((await service.GetHistoryAsync(batchId)).Count >= 7, "Lot history includes every stock and return event");
    Check(await context.Orders.Select(x => x.OrderCode).Distinct().CountAsync() == await context.Orders.CountAsync(), "Concurrent invoices have unique codes");
}
// A number correction preserves lot identity, stock, cost and all existing journal links.
await using (var context = Open())
{
    var before = await context.ProductBatches.AsNoTracking().SingleAsync(x => x.Id == batchId);
    var movements = await context.StockMovements.CountAsync();
    var details = await context.OrderDetails.CountAsync(x => x.BatchId == batchId);
    var corrected = await new InventoryService(context).RenameBatchAsync(batchId, new RenameBatchRequest
    {
        BatchNumber = " 000123 ",
        ExpectedBatchNumber = "LEGACY"
    }, userId);
    var after = await context.ProductBatches.AsNoTracking().SingleAsync(x => x.Id == batchId);
    Check(corrected.Id == batchId && after.BatchNumber == "000123", "Lot correction trims the number and preserves its ID");
    Check(after.ProductId == before.ProductId && after.CurrentQuantity == before.CurrentQuantity &&
        after.UnitCost == before.UnitCost && after.ExpirationDate == before.ExpirationDate && after.CreatedAt == before.CreatedAt,
        "Lot correction preserves stock, expiry, cost, product and creation date");
    Check(await context.StockMovements.CountAsync() == movements &&
        await context.OrderDetails.CountAsync(x => x.BatchId == batchId) == details,
        "Lot correction leaves stock movements and order links unchanged");
    var audit = await context.ProductAuditLogs.SingleAsync(x => x.Action == "Sửa số lô");
    Check(audit.ProductId == productId && audit.ChangedBy == "Test" && audit.ChangedAt != default &&
        audit.Details!.Contains("'LEGACY' -> '000123'") && audit.Details.Contains(batchId.ToString()) && audit.Details.Contains(userId.ToString()),
        "Lot correction records old and new numbers, actor, time and lot ID");
}
await using (var context = Open())
{
    var service = new InventoryService(context);
    foreach (var number in new[] { "", "   ", new string('x', 101), "000123" })
    {
        await Reject<PharmacyValidationException>(() => service.RenameBatchAsync(batchId, new RenameBatchRequest
        {
            BatchNumber = number,
            ExpectedBatchNumber = "000123"
        }, userId), "Invalid or unchanged lot number is rejected");
    }
    await Reject<PharmacyValidationException>(() => service.RenameBatchAsync(batchId, new RenameBatchRequest
    {
        BatchNumber = "STALE",
        ExpectedBatchNumber = "LEGACY"
    }, userId), "Stale lot number cannot overwrite a correction");
    await Reject<PharmacyValidationException>(() => service.RenameBatchAsync(Guid.NewGuid(), new RenameBatchRequest
    {
        BatchNumber = "MISSING",
        ExpectedBatchNumber = "LEGACY"
    }, userId), "Missing lot is rejected");

    await service.ReceiveAsync(productId, new CreateBatchRequest
    {
        BatchNumber = "DUPLICATE",
        ExpirationDate = expiry,
        Quantity = 1
    }, userId);
    await Reject<PharmacyValidationException>(() => service.RenameBatchAsync(batchId, new RenameBatchRequest
    {
        BatchNumber = "DUPLICATE",
        ExpectedBatchNumber = "000123"
    }, userId), "Correction cannot duplicate the same product, lot number and expiry");
    Check(await context.ProductAuditLogs.CountAsync(x => x.Action == "Sửa số lô") == 1 &&
        await context.ProductBatches.Where(x => x.Id == batchId).Select(x => x.BatchNumber).SingleAsync() == "000123",
        "Rejected corrections leave the lot number and audit unchanged");
}

// Export and restore only into another newly-created database on the loopback test cluster.
var pgBin = Environment.GetEnvironmentVariable("PHARMACY_TEST_PG_BIN") ?? "C:/Program Files/PostgreSQL/18/bin";
var backupConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["ConnectionStrings:DefaultConnection"] = connectionString,
    ["Backup:PgDumpPath"] = Path.Combine(pgBin, "pg_dump.exe")
}).Build();
var backupService = new DatabaseBackupService(backupConfiguration, NullLogger<DatabaseBackupService>.Instance);
var backupPath = Path.Combine(Path.GetTempPath(), "pharmacy-check-" + Guid.NewGuid().ToString("N") + ".dump");
var restoreListPath = backupPath + ".list";
try
{
    await using (var backup = await backupService.ExportAsync(CancellationToken.None))
    {
        var signature = new byte[5];
        var bytesRead = await backup.ReadAsync(signature);
        Check(bytesRead == signature.Length, "Backup archive header is complete");
        Check(System.Text.Encoding.ASCII.GetString(signature) == "PGDMP", "Backup has a PostgreSQL custom archive signature");
        backup.Position = 0;
        await using var file = File.Create(backupPath);
        await backup.CopyToAsync(file);
    }
    var restoredName = "pharmacy_restore_" + Guid.NewGuid().ToString("N");
    await using (var connection = new NpgsqlConnection(server))
    {
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("CREATE DATABASE " + restoredName, connection);
        await command.ExecuteNonQueryAsync();
    }
    var start = new System.Diagnostics.ProcessStartInfo
    {
        FileName = Path.Combine(pgBin, "pg_restore.exe"),
        UseShellExecute = false,
        RedirectStandardError = true
    };
    // A fresh PostgreSQL database already has public; skip only its CREATE SCHEMA entry.
    var listStart = new System.Diagnostics.ProcessStartInfo
    {
        FileName = start.FileName,
        UseShellExecute = false,
        RedirectStandardOutput = true
    };
    listStart.ArgumentList.Add("--list");
    listStart.ArgumentList.Add(backupPath);
    using (var listing = System.Diagnostics.Process.Start(listStart)!)
    {
        var list = await listing.StandardOutput.ReadToEndAsync();
        await listing.WaitForExitAsync();
        Check(listing.ExitCode == 0, "Backup archive inventory is readable");
        await File.WriteAllLinesAsync(restoreListPath, list.Split('\n').Where(line =>
            !System.Text.RegularExpressions.Regex.IsMatch(line, @"^\d+; \d+ \d+ SCHEMA - public ")));
    }
    foreach (var argument in new[] { "--exit-on-error", "--no-owner", "--no-acl", "--use-list", restoreListPath, "--dbname", restoredName, backupPath })
    {
        start.ArgumentList.Add(argument);
    }
    start.Environment["PGHOST"] = "127.0.0.1";
    start.Environment["PGPORT"] = "55439";
    start.Environment["PGUSER"] = "pharmacy_test";
    using var restore = System.Diagnostics.Process.Start(start)!;
    var restoreErrors = restore.StandardError.ReadToEndAsync();
    await restore.WaitForExitAsync();
    var restoreMessage = await restoreErrors;
    Check(restore.ExitCode == 0, "Backup restores into an empty database without errors: " + restoreMessage);

    await using var original = new NpgsqlConnection(connectionString);
    await using var restored = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(server) { Database = restoredName }.ConnectionString);
    await original.OpenAsync();
    await restored.OpenAsync();
    var tables = new List<string>();
    await using (var command = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename", original))
    await using (var reader = await command.ExecuteReaderAsync())
    {
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }
    }
    foreach (var table in tables)
    {
        var quoted = new NpgsqlCommandBuilder().QuoteIdentifier(table);
        var sql = "SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '' ORDER BY row_to_json(t)::text)), 'empty') FROM public." + quoted + " t";
        await using var sourceCommand = new NpgsqlCommand(sql, original);
        await using var restoredCommand = new NpgsqlCommand(sql, restored);
        Check(Equals(await sourceCommand.ExecuteScalarAsync(), await restoredCommand.ExecuteScalarAsync()), "Restored table matches all original rows: " + table);
    }
    var invalidConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:DefaultConnection"] = "Host=aws-0-test.pooler.supabase.com;Port=6543;Database=postgres;Username=test"
    }).Build();
    await Reject<PharmacyValidationException>(() => new DatabaseBackupService(invalidConfiguration,
        NullLogger<DatabaseBackupService>.Instance).ExportAsync(CancellationToken.None), "Backup rejects the Supabase transaction pooler before connecting");
}
finally
{
    if (File.Exists(backupPath))
    {
        File.Delete(backupPath);
    }
    if (File.Exists(restoreListPath))
    {
        File.Delete(restoreListPath);
    }
}
Console.WriteLine($"All {checks} PostgreSQL integration checks passed. Isolated database: {databaseName}");
Directory.CreateDirectory("artifacts/InventoryTests");
await File.WriteAllTextAsync("artifacts/InventoryTests/session.json", System.Text.Json.JsonSerializer.Serialize(new { databaseName, userId, productId, batchId }));

sealed class NoHttp : IHttpClientFactory
{
    public HttpClient CreateClient(string name)
    {
        throw new InvalidOperationException("Integration checks must not call external services.");
    }
}
