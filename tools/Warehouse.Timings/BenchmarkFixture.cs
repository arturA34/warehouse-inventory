using System.Data.Common;
using Microsoft.Data.Sqlite;
using Npgsql;
using Warehouse.Application;
using Warehouse.Desktop.Storage;
using Warehouse.Domain;
using Warehouse.Storage.Postgres;
using Warehouse.Storage.Sqlite;

// Only create new disposable databases. Never initialize or truncate a caller's database.
internal sealed class BenchmarkFixture : IDisposable
{
    internal IUnitOfWork Work { get; }
    internal StorageMode Mode { get; }
    internal readonly ArgonPasswords Passwords = new();
    internal readonly string Password = Guid.NewGuid().ToString("N");
    internal readonly UserAccount[] Users;
    internal string DatabaseVersion { get; }
    internal double PingMs { get; }
    internal readonly string DirectoryPath;
    readonly string? admin, name;
    public BenchmarkFixture(string provider)
    {
        Mode = provider == "sqlite" ? StorageMode.Sqlite : StorageMode.PostgreSql;
        DirectoryPath = Directory.CreateTempSubdirectory("warehouse-bench-").FullName;
        DbConnection db;
        if (Mode == StorageMode.Sqlite)
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(DirectoryPath,"stock.db"), ForeignKeys = true }.ToString();
            var sqlite = new SqliteUnitOfWork(cs); sqlite.Initialize(); Work = sqlite; db = new SqliteConnection(cs);
        }
        else
        {
            var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("WAREHOUSE_BENCH_PG")
                ?? throw new InvalidOperationException("Set WAREHOUSE_BENCH_PG for the disposable loopback test server."));
            if (cs.Host is not ("127.0.0.1" or "localhost")) throw new InvalidOperationException("Only a local test cluster is supported.");
            cs.Database = "postgres"; cs.Pooling=false; admin=cs.ToString();
            name = "whbench_" + Guid.NewGuid().ToString("N");
            using (var c = new NpgsqlConnection(admin)) { c.Open(); Exec(c, "CREATE DATABASE " + name); }
            cs.Database=name; cs.Pooling=true; cs.CommandTimeout=120;
            var pg = new PostgresUnitOfWork(cs.ToString()); pg.Initialize(); Work=pg; db=new NpgsqlConnection(cs.ToString());
        }
        using (db)
        {
            db.Open();
            using var probe=db.CreateCommand();
            probe.CommandText=Mode==StorageMode.Sqlite ? "SELECT sqlite_version()" : "SHOW server_version";
            DatabaseVersion=probe.ExecuteScalar()!.ToString()!;
            probe.CommandText="SELECT 1"; probe.ExecuteScalar();
            var watch=System.Diagnostics.Stopwatch.StartNew();
            for(var i=0;i<20;i++) probe.ExecuteScalar();
            PingMs=watch.Elapsed.TotalMilliseconds/20;
            Seed(db, Mode==StorageMode.PostgreSql);
        }
        Users=Enumerable.Range(1,20).Select(i=>new UserAccount(Guid.NewGuid(), $"reader{i}", Passwords.Hash(Password),Role.Auditor)).ToArray();
        Work.Execute(s => {foreach(var u in Users)s.Users.Add(u); return true;});
    }
    static void Exec(DbConnection connection,string sql,DbTransaction? tx=null)
    {
        using var c=connection.CreateCommand();c.Transaction=tx;c.CommandText=sql;c.CommandTimeout=180;c.ExecuteNonQuery();
    }
    static void Seed(DbConnection db,bool pg)
    {
        using var tx=db.BeginTransaction();
        void Run(string sql)=>Exec(db,sql,tx);
        string Pad(string n,int size)=>pg?$"lpad(({n})::text,{size},'0')":$"printf('%0{size}d',{n})";
        string Id(int kind,string n)
        {
            var s=$"('{kind:D8}-0000-0000-0000-' || {Pad(n,12)})";
            return pg?s+"::uuid":s;
        }
        string active=pg?"true":"1";
        long start=TimingFixture.From.AddHours(12).UtcTicks, day=TimeSpan.TicksPerDay;
        Run("CREATE TEMP TABLE ns AS "+(pg?"SELECT generate_series(0,99999) AS n":"WITH RECURSIVE seq(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM seq WHERE n<99999) SELECT n FROM seq"));
        Run($"INSERT INTO products SELECT {Id(1,"n")}, 'SKU-' || {Pad("n",6)}, 'SKU-' || {Pad("n",6)}, {Pad("n",12)}, 'Товар ' || n,'шт',{active} FROM ns");
        Run($"INSERT INTO warehouses SELECT {Id(2,"n")},'Склад ' || n, 'СКЛАД ' || n,{active} FROM ns WHERE n<10");
        // Document b=0..899: one receipt per warehouse/day. Two further documents contain the historical opening and closing movements.
        Run("CREATE TEMP TABLE hist AS SELECT n,n%10 AS w,(n/10)%90 AS d,2 AS q,((n/10)%90)*10+n%10 AS b,n AS m FROM ns "+
            "UNION ALL SELECT n,0,-1,1,900,100000+n/10 FROM ns WHERE n%10=0 "+
            "UNION ALL SELECT n,0,89,-1,901,110000+n/10 FROM ns WHERE n%10=0");
        Run($"INSERT INTO documents(id,kind,warehouse_id,status,number,created_at,posted_at) SELECT DISTINCT {Id(3,"b")},CASE WHEN q<0 THEN 1 ELSE 0 END,{Id(2,"w")},1,b+1,{start}+d*{day},{start}+d*{day} FROM hist");
        Run($"INSERT INTO document_lines(document_id,product_id,quantity,unit_cost,position) SELECT {Id(3,"b")},{Id(1,"n")},abs(q),CASE WHEN q>0 THEN 10 ELSE NULL END,n FROM hist");
        Run($"INSERT INTO movements(id,document_id,warehouse_id,product_id,quantity,value,occurred_at) SELECT {Id(4,"m")},{Id(3,"b")},{Id(2,"w")},{Id(1,"n")},q,q*10,{start}+d*{day} FROM hist");
        Run($"INSERT INTO stock SELECT {Id(2,"n%10")},{Id(1,"n")},2,20 FROM ns");
        Run("UPDATE counters SET value=902 WHERE name='document_number'");
        foreach(var (table,count) in new[]{("products",100000),("warehouses",10),("documents",902),("document_lines",120000),("movements",120000),("stock",100000)})
        {
            using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="SELECT COUNT(*) FROM "+table;
            if(Convert.ToInt32(c.ExecuteScalar())!=count) throw new InvalidDataException("Incorrect fixture: "+table);
        }
        tx.Commit();
    }
    public void Dispose()
    {
        if(admin!=null)
        {
            NpgsqlConnection.ClearAllPools();
            using var c = new NpgsqlConnection(admin);c.Open();Exec(c,"DROP DATABASE "+name);
        }
        else SqliteConnection.ClearAllPools();
        Directory.Delete(DirectoryPath,recursive:true);
    }
}
