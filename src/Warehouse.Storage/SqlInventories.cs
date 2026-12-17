using System.Data.Common;
using Warehouse.Application;
using Warehouse.Domain;

namespace Warehouse.Storage;

internal sealed class SqlInventories(SqlCommands sql) : IRepository<InventorySession>
{
    private const string SelectLines = "SELECT inventory_id,product_id,book_quantity,book_value,actual_quantity,surplus_unit_cost FROM inventory_lines";
    private const string SelectAdjustments = "SELECT inventory_id,document_id FROM inventory_adjustments";
    private const string SortLines = " ORDER BY position,product_id";
    private readonly SqlTable table = new(sql, "inventories", "id,warehouse_id,status,started_at,finished_at");

    public InventorySession? Find(Guid id)
    {
        var header = table.Read(ReadHeader, " WHERE id=@p0", id).SingleOrDefault();
        if (header is null) return null;
        var lines = sql.Query(SelectLines + " WHERE inventory_id=@p0" + SortLines, ReadLine, id).Select(item => item.Line);
        var adjustments = sql.Query(SelectAdjustments + " WHERE inventory_id=@p0 ORDER BY position", ReadAdjustment, id);
        return header.Restore(lines, adjustments.Select(item => item.DocumentId).ToArray());
    }

    public IReadOnlyList<InventorySession> All()
    {
        var lines = sql.Query(SelectLines + SortLines, ReadLine).ToLookup(item => item.InventoryId, item => item.Line);
        var adjustments = sql.Query(SelectAdjustments + " ORDER BY position", ReadAdjustment)
            .ToLookup(item => item.InventoryId, item => item.DocumentId);
        return table.Read(ReadHeader).Select(header => header.Restore(lines[header.Id], adjustments[header.Id].ToArray())).ToArray();
    }

    public void Add(InventorySession inventory)
    {
        table.Insert(Values(inventory));
        InsertDetails(inventory);
    }

    public void Update(InventorySession inventory)
    {
        table.Update(Values(inventory));
        sql.Execute("DELETE FROM inventory_lines WHERE inventory_id=@p0", inventory.Id);
        sql.Execute("DELETE FROM inventory_adjustments WHERE inventory_id=@p0", inventory.Id);
        InsertDetails(inventory);
    }

    private void InsertDetails(InventorySession inventory)
    {
        for (var position = 0; position < inventory.Lines.Count; position++)
        {
            var line = inventory.Lines[position];
            sql.Execute("""
                INSERT INTO inventory_lines (inventory_id,product_id,book_quantity,book_value,actual_quantity,surplus_unit_cost,position)
                VALUES (@p0,@p1,@p2,@p3,@p4,@p5,@p6)
                """, inventory.Id, line.ProductId, line.BookQuantity, line.BookValue, line.ActualQuantity, line.SurplusUnitCost, position);
        }
        for (var position = 0; position < inventory.AdjustmentDocumentIds.Count; position++)
            sql.Execute("INSERT INTO inventory_adjustments (inventory_id,position,document_id) VALUES (@p0,@p1,@p2)",
                inventory.Id, position, inventory.AdjustmentDocumentIds[position]);
    }

    private static SqlValue[] Values(InventorySession item) => [item.Id, item.WarehouseId, (int)item.Status, item.StartedAt, item.FinishedAt];
    private static Header ReadHeader(DbDataReader row) => new(row.GetGuid(0), row.GetGuid(1), (InventoryStatus)row.GetInt32(2), row.Time(3), row.NullableTime(4));
    private static (Guid InventoryId, InventoryLine Line) ReadLine(DbDataReader row) =>
        (row.GetGuid(0), new InventoryLine(row.GetGuid(1), row.GetDecimal(2), row.GetDecimal(3), row.NullableDecimal(4), row.NullableDecimal(5)));
    private static (Guid InventoryId, Guid DocumentId) ReadAdjustment(DbDataReader row) => (row.GetGuid(0), row.GetGuid(1));

    private sealed record Header(Guid Id, Guid Warehouse, InventoryStatus Status, DateTimeOffset Started, DateTimeOffset? Finished)
    {
        public InventorySession Restore(IEnumerable<InventoryLine> lines, IReadOnlyList<Guid> adjustments) =>
            InventorySession.Restore(Id, Warehouse, lines, Started, Status, Finished, adjustments);
    }
}
