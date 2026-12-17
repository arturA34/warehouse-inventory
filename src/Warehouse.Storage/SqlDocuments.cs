using System.Data.Common;
using Warehouse.Application;
using Warehouse.Domain;

namespace Warehouse.Storage;

internal sealed class SqlDocuments(SqlCommands sql) : IRepository<StockDocument>
{
    private const string SelectLines = "SELECT document_id,product_id,quantity,unit_cost FROM document_lines";
    private const string SortLines = " ORDER BY position,product_id";
    private readonly SqlTable table = new(sql, "documents",
        "id,kind,warehouse_id,destination_id,inventory_id,status,number,created_at,posted_at,reversed_at");

    public StockDocument? Find(Guid id)
    {
        var header = table.Read(ReadHeader, " WHERE id=@p0", id).SingleOrDefault();
        return header?.Restore(sql.Query(SelectLines + " WHERE document_id=@p0" + SortLines, ReadLine, id).Select(item => item.Line));
    }

    public IReadOnlyList<StockDocument> All()
    {
        var lines = sql.Query(SelectLines + SortLines, ReadLine).ToLookup(item => item.DocumentId, item => item.Line);
        return table.Read(ReadHeader).Select(header => header.Restore(lines[header.Id])).ToArray();
    }

    public void Add(StockDocument document)
    {
        table.Insert(Values(document));
        InsertLines(document);
    }

    public void Update(StockDocument document)
    {
        table.Update(Values(document));
        sql.Execute("DELETE FROM document_lines WHERE document_id=@p0", document.Id);
        InsertLines(document);
    }

    private void InsertLines(StockDocument document)
    {
        for (var position = 0; position < document.Lines.Count; position++)
        {
            var line = document.Lines[position];
            sql.Execute("INSERT INTO document_lines (document_id,product_id,quantity,unit_cost,position) VALUES (@p0,@p1,@p2,@p3,@p4)",
                document.Id, line.ProductId, line.Quantity, line.UnitCost, position);
        }
    }

    private static SqlValue[] Values(StockDocument document) => [document.Id, (int)document.Kind, document.WarehouseId,
        document.DestinationId, document.InventoryId, (int)document.Status, document.Number, document.CreatedAt, document.PostedAt, document.ReversedAt];

    private static Header ReadHeader(DbDataReader row) => new(row.GetGuid(0), (DocumentKind)row.GetInt32(1), row.GetGuid(2),
        row.NullableId(3), row.NullableId(4), (DocumentStatus)row.GetInt32(5), row.NullableNumber(6), row.Time(7),
        row.NullableTime(8), row.NullableTime(9));

    private static (Guid DocumentId, DocumentLine Line) ReadLine(DbDataReader row) =>
        (row.GetGuid(0), new DocumentLine(row.GetGuid(1), row.GetDecimal(2), row.NullableDecimal(3)));

    private sealed record Header(Guid Id, DocumentKind Kind, Guid Warehouse, Guid? Destination, Guid? Inventory,
        DocumentStatus Status, long? Number, DateTimeOffset Created, DateTimeOffset? Posted, DateTimeOffset? Reversed)
    {
        public StockDocument Restore(IEnumerable<DocumentLine> lines)
        {
            var draft = StockDocument.Draft(Id, Kind, Warehouse, Destination, lines, Created, Inventory);
            return Status switch
            {
                DocumentStatus.Draft when Number is null && Posted is null && Reversed is null => draft,
                DocumentStatus.Posted when Number is { } number && Posted is { } posted && Reversed is null => draft.Post(number, posted),
                DocumentStatus.Reversed when Number is { } number && Posted is { } posted && Reversed is { } reversed =>
                    draft.Post(number, posted).Reverse(reversed),
                _ => throw new InvalidDataException("Invalid stored document status or posting details.")
            };
        }
    }
}
