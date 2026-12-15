using Microsoft.EntityFrameworkCore;
using Pharmacy.Core.DTOs;
using Pharmacy.Core.Entities;
using Pharmacy.Core.Exceptions;
using Pharmacy.Core.Interfaces;
using Pharmacy.Infrastructure.Data;
using Pharmacy.Core.Rules;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Pharmacy.Infrastructure.Services
{
    public class InventoryService : IInventoryService
    {
        private readonly PharmacyDbContext _context;

        public InventoryService(PharmacyDbContext context)
        {
            _context = context;
        }

        #region Main logic

        public async Task<BatchDto> ReceiveAsync(Guid productId, CreateBatchRequest request, Guid userId)
        {
            if (request.Quantity <= 0 || string.IsNullOrWhiteSpace(request.BatchNumber) ||
                request.ExpirationDate == default || request.ImportPrice < 0)
            {
                throw new PharmacyValidationException("Thông tin nhập hàng không hợp lệ.");
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { productId, request }))));
            if (request.RequestId.HasValue)
            {
                var key = BitConverter.ToInt64(request.RequestId.Value.ToByteArray(), 0);
                await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})");
                var previous = await _context.StockMovements.Include(x => x.Batch).ThenInclude(x => x!.Product)
                    .FirstOrDefaultAsync(x => x.RequestId == request.RequestId);
                if (previous != null)
                {
                    if (previous.UserId != userId || previous.RequestHash != hash)
                    {
                        throw new PharmacyValidationException("Mã nhập hàng đã dùng cho yêu cầu khác.");
                    }
                    return MapBatch(previous.Batch!);
                }
            }
            // Lock the product before finding a lot, so repeated receipts use one existing lot.
            await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({120501}, {productId.GetHashCode()})");
            var product = await _context.Products.FirstOrDefaultAsync(x => x.Id == productId);
            if (product == null)
            {
                throw new PharmacyValidationException("Không tìm thấy thuốc.");
            }

            var number = request.BatchNumber.Trim();
            var expiry = DateTime.SpecifyKind(request.ExpirationDate.Date, DateTimeKind.Utc);
            var batch = await _context.ProductBatches.FirstOrDefaultAsync(x =>
                x.ProductId == productId && x.BatchNumber == number && x.ExpirationDate == expiry);
            var price = request.ImportPrice ?? product.ImportPrice;
            if (batch == null)
            {
                batch = new ProductBatch
                {
                    Id = Guid.NewGuid(),
                    ProductId = productId,
                    Product = product,
                    BatchNumber = number,
                    ExpirationDate = expiry,
                    UnitCost = price
                };
                _context.ProductBatches.Add(batch);
            }
            else
            {
                await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM product_batches WHERE id = {batch.Id} FOR UPDATE");
                await _context.Entry(batch).ReloadAsync();
            }

            // Maintain the remaining lot's weighted cost when the same lot is received again.
            var quantity = checked(batch.CurrentQuantity + request.Quantity);
            batch.UnitCost = decimal.Round(
                (batch.CurrentQuantity * batch.UnitCost + request.Quantity * price) / quantity,
                2, MidpointRounding.AwayFromZero);
            batch.CurrentQuantity = quantity;
            _context.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(),
                BatchId = batch.Id,
                Batch = batch,
                Type = "Receipt",
                RequestId = request.RequestId,
                RequestHash = hash,
                Quantity = request.Quantity,
                StockValue = request.Quantity * price,
                UserId = userId,
                Reference = "NH-" + Guid.NewGuid().ToString("N"),
                Reason = "Nhập hàng"
            });
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return MapBatch(batch);
        }

        public async Task<BatchDto> AdjustAsync(Guid batchId, StockAdjustmentRequest request, Guid userId)
        {
            if (request.Quantity < 0 || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 3)
            {
                throw new PharmacyValidationException("Nhập số lượng thực tế và lý do điều chỉnh (ít nhất 3 ký tự).");
            }
            using var transaction = await _context.Database.BeginTransactionAsync();
            await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM product_batches WHERE id = {batchId} FOR UPDATE");
            var batch = await _context.ProductBatches.Include(x => x.Product).FirstOrDefaultAsync(x => x.Id == batchId);
            if (batch == null)
            {
                throw new PharmacyValidationException("Không tìm thấy lô hàng.");
            }
            if (batch.CurrentQuantity != request.ExpectedQuantity)
            {
                throw new InsufficientStockException("Tồn kho đã thay đổi. Hãy tải lại số lượng trước khi điều chỉnh.");
            }
            var difference = request.Quantity - batch.CurrentQuantity;
            if (difference == 0)
            {
                throw new PharmacyValidationException("Số lượng không thay đổi.");
            }
            _context.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(),
                BatchId = batchId,
                Type = "Adjustment",
                Quantity = difference,
                StockValue = difference * batch.UnitCost,
                UserId = userId,
                Reference = "DC-" + Guid.NewGuid().ToString("N"),
                Reason = request.Reason.Trim()
            });
            batch.CurrentQuantity = request.Quantity;
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return MapBatch(batch);
        }

        public async Task<BatchDto> RenameBatchAsync(Guid batchId, RenameBatchRequest request, Guid userId)
        {
            // Validate the dedicated request before touching persisted lot data.
            if (string.IsNullOrWhiteSpace(request.BatchNumber) || request.BatchNumber.Length > 100 ||
                string.IsNullOrWhiteSpace(request.ExpectedBatchNumber) || request.ExpectedBatchNumber.Length > 100)
            {
                throw new PharmacyValidationException("Số lô không được trống và tối đa 100 ký tự.");
            }

            var number = request.BatchNumber.Trim();
            using var transaction = await _context.Database.BeginTransactionAsync();
            var productId = await _context.ProductBatches.AsNoTracking()
                .Where(x => x.Id == batchId)
                .Select(x => (Guid?)x.ProductId)
                .SingleOrDefaultAsync();
            if (!productId.HasValue)
            {
                throw new PharmacyValidationException("Không tìm thấy lô hàng.");
            }

            // Use the receipt lock first so receiving and renaming cannot create duplicate lots.
            await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({120501}, {productId.Value.GetHashCode()})");
            await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM product_batches WHERE id = {batchId} FOR UPDATE");
            var batch = await _context.ProductBatches.Include(x => x.Product).SingleAsync(x => x.Id == batchId);
            if (!string.Equals(batch.BatchNumber, request.ExpectedBatchNumber, StringComparison.Ordinal))
            {
                throw new PharmacyValidationException("Số lô đã thay đổi. Hãy tải lại danh sách lô trước khi sửa.");
            }
            if (string.Equals(batch.BatchNumber, number, StringComparison.Ordinal))
            {
                throw new PharmacyValidationException("Số lô không thay đổi.");
            }
            if (await _context.ProductBatches.AsNoTracking().AnyAsync(x =>
                x.Id != batchId && x.ProductId == batch.ProductId &&
                x.BatchNumber == number && x.ExpirationDate.Date == batch.ExpirationDate.Date))
            {
                throw new PharmacyValidationException("Số lô và hạn sử dụng đã tồn tại cho thuốc này. Không thể gộp lô bằng cách sửa số lô.");
            }

            var actor = await _context.Users.AsNoTracking()
                .Where(x => x.Id == userId)
                .Select(x => x.FullName)
                .SingleOrDefaultAsync();
            if (actor == null)
            {
                throw new UnauthorizedAccessException();
            }

            // Save the correction and its audit together; stock and financial fields stay untouched.
            _context.ProductAuditLogs.Add(new ProductAuditLog
            {
                Id = Guid.NewGuid(),
                ProductId = batch.ProductId,
                ProductName = batch.Product!.Name,
                Action = "Sửa số lô",
                ChangedBy = actor,
                ChangedAt = DateTime.UtcNow,
                Details = $"Số lô: '{batch.BatchNumber}' -> '{number}'. Hạn sử dụng: {batch.ExpirationDate:dd/MM/yyyy}. Mã lô: {batch.Id}. Người sửa: {userId}."
            });
            batch.BatchNumber = number;
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return MapBatch(batch);
        }

        public async Task<List<StockMovementDto>> GetHistoryAsync(Guid batchId)
        {
            return await _context.StockMovements.AsNoTracking()
                .Where(x => x.BatchId == batchId)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new StockMovementDto
                {
                    Id = x.Id,
                    CreatedAt = x.CreatedAt,
                    Type = x.Type,
                    Quantity = x.Quantity,
                    Reference = x.Reference,
                    Reason = x.Reason
                }).ToListAsync();
        }

        public async Task<StockReportDto> GetReportAsync(DateTime start, DateTime end)
        {
            BusinessDate.Check(start, end);
            var from = BusinessDate.Start(start);
            var until = BusinessDate.Start(end.AddDays(1));
            var coverage = await _context.StockMovements.MinAsync(x => (DateTime?)x.CreatedAt);
            var hasLegacyPeriod = coverage.HasValue && from < BusinessDate.Start(coverage.Value.AddHours(7));
            var movements = await _context.StockMovements.AsNoTracking()
                .Include(x => x.Batch).ThenInclude(x => x!.Product)
                .Where(x => x.CreatedAt < until)
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
                .ToListAsync();
            var result = new StockReportDto { CoverageStart = coverage, HasLegacyPeriod = hasLegacyPeriod };
            foreach (var group in movements.GroupBy(x => x.BatchId))
            {
                var batch = group.First().Batch!;
                var product = batch.Product!;
                var period = group.Where(x => x.CreatedAt >= from && x.Type != "Opening").ToList();
                var before = group.Where(x => x.CreatedAt < from || x.Type == "Opening").ToList();
                result.Items.Add(new StockReportItemDto
                {
                    ProductId = product.Id,
                    BatchId = batch.Id,
                    Name = product.Name,
                    Unit = product.Unit,
                    BatchNumber = batch.BatchNumber,
                    ExpirationDate = batch.ExpirationDate,
                    ImportPrice = batch.UnitCost,
                    SellingPrice = product.SellingPrice,
                    OpeningQuantity = hasLegacyPeriod ? null : before.Sum(x => x.Quantity),
                    ReceivedQuantity = hasLegacyPeriod ? null : period.Where(x => x.Type == "Receipt").Sum(x => x.Quantity),
                    SoldQuantity = -period.Where(x => x.Type == "Sale").Sum(x => x.Quantity),
                    ReturnedQuantity = period.Where(x => x.Type == "Return" || x.Type == "Cancellation").Sum(x => x.Quantity),
                    AdjustedQuantity = period.Where(x => x.Type == "Adjustment").Sum(x => x.Quantity),
                    ClosingQuantity = group.Sum(x => x.Quantity),
                    ReceiptAmount = hasLegacyPeriod ? null : period.Where(x => x.Type == "Receipt").Sum(x => x.StockValue),
                    CostAmount = period.Sum(x => x.CostAmount),
                    RevenueAmount = period.Sum(x => x.RevenueAmount),
                    ClosingValue = group.Sum(x => x.StockValue)
                });
            }

            if (coverage.HasValue && from < coverage.Value)
            {
                // Old sales have no journal entry; cancelled legacy orders have no reliable cancellation time.
                var legacyOrders = await _context.Orders.AsNoTracking()
                    .Include(x => x.Details).ThenInclude(x => x.Batch).ThenInclude(x => x!.Product)
                    .Where(x => x.CreatedAt >= from && x.CreatedAt < until && x.CreatedAt < coverage.Value
                        && (x.Status != "Cancelled" || x.CancelledAt >= coverage.Value))
                    .ToListAsync();
                if (legacyOrders.Count > 0)
                {
                    result.HasLegacyPeriod = true;
                    foreach (var item in result.Items)
                    {
                        item.OpeningQuantity = null;
                        item.ReceivedQuantity = null;
                        item.ReceiptAmount = null;
                    }
                }
                var rows = result.Items.ToDictionary(x => x.BatchId);
                foreach (var order in legacyOrders)
                {
                    foreach (var detail in order.Details)
                    {
                        if (!rows.TryGetValue(detail.BatchId, out var row))
                        {
                            var batch = detail.Batch!;
                            var product = batch.Product!;
                            row = new StockReportItemDto
                            {
                                ProductId = product.Id,
                                BatchId = batch.Id,
                                Name = product.Name,
                                Unit = product.Unit,
                                BatchNumber = batch.BatchNumber,
                                ExpirationDate = batch.ExpirationDate,
                                ImportPrice = batch.UnitCost,
                                SellingPrice = product.SellingPrice,
                                OpeningQuantity = null,
                                ReceivedQuantity = null,
                                ClosingQuantity = null,
                                ReceiptAmount = null,
                                ClosingValue = null
                            };
                            rows.Add(batch.Id, row);
                            result.Items.Add(row);
                        }
                        row.SoldQuantity += detail.Quantity * detail.ConversionValue;
                        row.CostAmount += detail.Quantity * detail.CostPrice;
                        row.RevenueAmount += OrderAmounts.NetLine(order, detail);
                    }
                }
            }
            result.Items = result.Items.OrderBy(x => x.Name).ThenBy(x => x.ExpirationDate).ToList();
            return result;
        }

        #endregion

        #region Helpers

        private static BatchDto MapBatch(ProductBatch batch)
        {
            return new BatchDto
            {
                Id = batch.Id,
                ProductId = batch.ProductId,
                ProductName = batch.Product?.Name,
                BatchNumber = batch.BatchNumber,
                ExpirationDate = batch.ExpirationDate,
                CurrentQuantity = batch.CurrentQuantity,
                ImportPrice = batch.UnitCost
            };
        }

        #endregion
    }
}
