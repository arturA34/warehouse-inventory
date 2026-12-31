using System.Data.Common;
using Warehouse.Application;
using Warehouse.Domain;

namespace Warehouse.Storage;

internal sealed class SqlSession(SqlCommands sql) : IWarehouseSession
{
    public IProductRepository Products { get; } = new SqlProducts(sql);
    public IRepository<WarehouseSite> Warehouses { get; } = new SqlRepository<WarehouseSite>(sql, "warehouses",
        "id,name,name_key,is_active", row => new(row.GetGuid(0), row.GetString(1), row.GetBoolean(3)),
        site => [site.Id, site.Name, SqlRepository.Key(site.Name), site.IsActive]);
    public IRepository<MinimumStock> Minimums { get; } = new SqlRepository<MinimumStock>(sql, "minimums",
        "id,warehouse_id,product_id,quantity", row => new(row.GetGuid(0), new StockKey(row.GetGuid(1), row.GetGuid(2)), row.GetDecimal(3)),
        minimum => [minimum.Id, minimum.Key.WarehouseId, minimum.Key.ProductId, minimum.Quantity]);
    public IRepository<StockDocument> Documents { get; } = new SqlDocuments(sql);
    public IRepository<InventorySession> Inventories { get; } = new SqlInventories(sql);
    public IUserRepository Users { get; } = new SqlUsers(sql);
    public IStockRepository Stock { get; } = new SqlStock(sql);
    public IAppendRepository<StockMovement> Movements { get; } = new SqlRepository<StockMovement>(sql, "movements",
        "id,document_id,warehouse_id,product_id,quantity,value,occurred_at,reverses_movement_id",
        row => new(row.GetGuid(0), row.GetGuid(1), new StockKey(row.GetGuid(2), row.GetGuid(3)), row.GetDecimal(4),
            row.GetDecimal(5), row.Time(6), row.NullableId(7)),
        movement => [movement.Id, movement.DocumentId, movement.Key.WarehouseId, movement.Key.ProductId,
            movement.Quantity, movement.Value, movement.OccurredAt, movement.ReversesMovementId]);
    public IAppendRepository<AuditEntry> Audit { get; } = new SqlRepository<AuditEntry>(sql, "audit",
        "id,actor_id,action,entity_id,occurred_at",
        row => new(row.GetGuid(0), row.NullableId(1), row.GetString(2), row.NullableId(3), row.Time(4)),
        audit => [audit.Id, audit.ActorId, audit.Action, audit.EntityId, audit.OccurredAt]);

    public Guid? InventoryLockOwner(StockKey key) => sql.Query<Guid?>(
        "SELECT inventory_id FROM inventory_locks WHERE warehouse_id=@p0 AND product_id=@p1",
        row => row.GetGuid(0), key.WarehouseId, key.ProductId).SingleOrDefault();

    public long NextDocumentNumber() => sql.Int64("UPDATE counters SET value = value + 1 WHERE name = 'document_number' RETURNING value");
}

internal static class SqlRepository
{
    public static string Key(string value) => value.ToUpperInvariant();
}

internal sealed class SqlTable(SqlCommands sql, string table, string columns)
{
    public List<T> Read<T>(Func<DbDataReader, T> read, string condition = "", params SqlValue[] values) =>
        sql.Query($"SELECT {columns} FROM {table}{condition}", read, values);

    public void Insert(SqlValue[] values)
    {
        var parameters = string.Join(",", Enumerable.Range(0, values.Length).Select(index => $"@p{index}"));
        sql.Execute($"INSERT INTO {table} ({columns}) VALUES ({parameters})", values);
    }

    public void Update(SqlValue[] values)
    {
        var assignments = string.Join(",", columns.Split(',').Skip(1).Select((column, index) => $"{column}=@p{index + 1}"));
        if (sql.Execute($"UPDATE {table} SET {assignments} WHERE id=@p0", values) != 1)
            throw new InvalidOperationException("Update requires an existing entity.");
    }
}

internal class SqlRepository<T>(SqlCommands sql, string name, string columns, Func<DbDataReader, T> read, Func<T, SqlValue[]> write)
    : IRepository<T>, IAppendRepository<T> where T : class
{
    private readonly SqlTable table = new(sql, name, columns);

    public T? Find(Guid id) => Find(" WHERE id=@p0", id);
    public IReadOnlyList<T> All() => table.Read(read);
    public void Add(T entity) => table.Insert(write(entity));
    public void Update(T entity) => table.Update(write(entity));
    protected T? Find(string condition, SqlValue value) => table.Read(read, condition, value).SingleOrDefault();
}

internal sealed class SqlProducts(SqlCommands sql) : SqlRepository<Product>(sql, "products",
    "id,sku,sku_key,barcode,name,unit,is_active",
    row => new Product(row.GetGuid(0), row.GetString(1), row.GetString(3), row.GetString(4), row.GetString(5), row.GetBoolean(6)),
    product => [product.Id, product.Sku, SqlRepository.Key(product.Sku), product.Barcode, product.Name, product.Unit, product.IsActive]), IProductRepository
{
    private readonly SqlCommands store = sql;

    public Product? BySku(string sku) => Find(" WHERE sku_key=@p0", SqlRepository.Key(sku));
    public Product? ByBarcode(string barcode) => Find(" WHERE barcode=@p0", barcode);

    public ProductPage Search(string query, bool includeArchived, int skip, int take)
    {
        // Keep .NET ordinal Unicode semantics; backend collations differ (including Cyrillic).
        // Filter while reading, before parsing IDs or constructing products for nonmatches.
        var matches = new List<Product>();
        store.Visit("SELECT id,sku,barcode,name,unit,is_active FROM products" +
            (includeArchived ? "" : " WHERE is_active"), row =>
        {
            var sku = row.GetString(1);
            var barcode = row.GetString(2);
            var name = row.GetString(3);
            if (sku.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                barcode.Contains(query, StringComparison.Ordinal))
                matches.Add(new Product(row.GetGuid(0), sku, barcode, name, row.GetString(4), row.GetBoolean(5)));
        });
        var page = matches.OrderBy(p => p.Sku, StringComparer.Ordinal).ThenBy(p => p.Id).Skip(skip).Take(take).ToArray();
        return new ProductPage(page, matches.Count);
    }
}

internal sealed class SqlUsers(SqlCommands sql) : SqlRepository<UserAccount>(sql, "users",
    "id,login,login_key,password_hash,role,failed_attempts,is_enabled",
    row => new UserAccount(row.GetGuid(0), row.GetString(1), row.GetString(3), (Role)row.GetInt32(4), row.GetInt32(5), row.GetBoolean(6)),
    user => [user.Id, user.Login, SqlRepository.Key(user.Login), user.PasswordHash, (int)user.Role, user.FailedAttempts, user.IsEnabled]), IUserRepository
{
    public UserAccount? ByLogin(string login) => Find(" WHERE login_key=@p0", SqlRepository.Key(login));
}

internal sealed class SqlStock(SqlCommands sql) : IStockRepository
{
    private const string Select = "SELECT warehouse_id,product_id,quantity,value FROM stock";

    public StockBalance? Find(StockKey key) => sql.Query(Select + " WHERE warehouse_id=@p0 AND product_id=@p1",
        Read, key.WarehouseId, key.ProductId).SingleOrDefault();

    public IReadOnlyList<StockBalance> All() => sql.Query(Select, Read);

    public void Put(StockBalance balance) => sql.Execute("""
        INSERT INTO stock (warehouse_id,product_id,quantity,value) VALUES (@p0,@p1,@p2,@p3)
        ON CONFLICT (warehouse_id,product_id) DO UPDATE SET quantity=excluded.quantity,value=excluded.value
        """, balance.Key.WarehouseId, balance.Key.ProductId, balance.Quantity, balance.Value);

    private static StockBalance Read(DbDataReader row) => new(new StockKey(row.GetGuid(0), row.GetGuid(1)), row.GetDecimal(2), row.GetDecimal(3));
}
