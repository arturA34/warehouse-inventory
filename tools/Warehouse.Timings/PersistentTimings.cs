using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using System.ComponentModel;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QuestPDF.Infrastructure;
using Warehouse.Application;
using Warehouse.Desktop;
using Warehouse.Desktop.Reports;
using Warehouse.Desktop.Storage;
using Warehouse.Desktop.ViewModels;
using Warehouse.Desktop.Views;

internal static class PersistentTimings
{
    sealed class Meter(IUnitOfWork work) : IUnitOfWork
    {
        long ticks;
        public double Milliseconds => Interlocked.Read(ref ticks)*1000d/Stopwatch.Frequency;
        public T Execute<T>(Func<IWarehouseSession,T> fn) => Measure(() => work.Execute(fn));
        public T Read<T>(Func<IWarehouseSession,T> fn) => Measure(() => work.Read(fn));
        private T Measure<T>(Func<T> action)
        {
            long t=Stopwatch.GetTimestamp();
            try { return action(); }
            finally { Interlocked.Add(ref ticks,Stopwatch.GetTimestamp()-t); }
        }
    }
    sealed record QueryTime(string Statement,double Ms);
    sealed record Sample(string Scenario,int Round,double ElapsedMs,double UnitOfWorkMs,double BeforeFrameMs,long BackgroundOps,double? TargetMs,IReadOnlyList<QueryTime> Queries);
    public static int Run(string provider,string output)
    {
        if(File.Exists(output)) throw new IOException("Choose a new results filename.");
        using var f=new BenchmarkFixture(provider);
        var meter=new Meter(f.Work);
        var exporter=new DesktopReportExporter(new ExcelReportExporter(),new PdfReportExporter(LicenseType.Community));
        var connection=new StorageConnection(f.Work,f.Passwords,exporter);
        var services=new DesktopServices(m=>m==f.Mode?connection with {Work=meter}:throw new InvalidOperationException("Wrong mode"));
        var readers=f.Users.Skip(1).Select(a=>{
            var session=new DesktopSession(connection);session.SignIn(a.Login,f.Password);return session.Catalog;
        }).ToArray();
        var rows=new List<Sample>(); long operations=0;
        var activeQueries=new AsyncLocal<List<QueryTime>?>();
        using var listener=new ActivityListener
        {
            ShouldListenTo=source=>source.Name=="Warehouse.Storage.Queries",
            Sample=(ref ActivityCreationOptions<ActivityContext> _)=>activeQueries.Value==null ?
                ActivitySamplingResult.None : ActivitySamplingResult.AllData,
            ActivityStopped=span=>
            {
                if(activeQueries.Value is { } queries)
                    lock(queries) queries.Add(new((string)span.GetTagItem("db.query.text")!,span.Duration.TotalMilliseconds));
            }
        };
        ActivitySource.AddActivityListener(listener);
        var meta=new { os=RuntimeInformation.OSDescription,cpu=Environment.GetEnvironmentVariable("WAREHOUSE_BENCH_CPU")??"unreported",
            architecture=RuntimeInformation.ProcessArchitecture.ToString(),logicalCpus=Environment.ProcessorCount,
            availableMiB=GC.GetGCMemoryInfo().TotalAvailableMemoryBytes/(1024*1024),runtime=Environment.Version.ToString(),
            commit=Environment.GetEnvironmentVariable("WAREHOUSE_BENCH_SHA")??"unreported",database=provider,version=f.DatabaseVersion,
            sourceDiffSha256=Environment.GetEnvironmentVariable("WAREHOUSE_BENCH_DIFF"),connection=provider=="sqlite"?"private local file":"loopback TCP on same machine",pingSelect1Ms=f.PingMs,
            display=OperatingSystem.IsWindows()?"Windows desktop":Environment.GetEnvironmentVariable("DISPLAY"),
            tempLocation=Path.GetTempPath(),fixture="migrated test DB; database and OS caches are not evicted",background="19 independent authenticated barcode clients; continuous 100 ms think time",products=100000,warehouses=10,users=20,movements=120000,documents=902,
            period="2025-12-31..2026-03-31; Q1 2026; 10000 opening + 100000 receipts + 10000 issues"};
        void Save(bool complete)
        {
            var summary=rows.Where(x=>x.Round>0).GroupBy(x=>x.Scenario).Select(g=>{
                var xs=g.OrderBy(x=>x.ElapsedMs).ToArray();var worst=xs[^1];return new {
                    scenario=g.Key,n=xs.Length,medianMs=(xs[(xs.Length-1)/2].ElapsedMs+xs[xs.Length/2].ElapsedMs)/2,
                    maxMs=worst.ElapsedMs,targetMs=worst.TargetMs,exceeded=g.Count(x=>x.ElapsedMs>x.TargetMs),
                    worstRound=worst.Round,slowestUnitOfWorkMs=worst.UnitOfWorkMs,slowestBeforeFrameMs=worst.BeforeFrameMs};});
            File.WriteAllText(output+".partial",JsonSerializer.Serialize(new{complete,meta,summary,samples=rows},
                new JsonSerializerOptions{WriteIndented=true})); File.Move(output+".partial",output,true);
        }
        Save(false);
        return AppBuilder.Configure(()=>new App(services)).UsePlatformDetect().AfterSetup(builder=>
            Dispatcher.UIThread.Post(async ()=>
            {
                var life=(IClassicDesktopStyleApplicationLifetime)builder.Instance!.ApplicationLifetime!;
                try
                {
                    var w=(MainWindow)life.MainWindow!;await Frame(w);
                    var main=(MainViewModel)w.DataContext!;main.SignIn.SelectedMode=main.SignIn.Modes.Single(x=>x.Mode==f.Mode);
                    main.SignIn.Login=f.Users[0].Login;await main.SignIn.SignInAsync(f.Password);
                    if(main.Screen is not WorkspaceViewModel vm) throw new InvalidDataException("Actual client login failed.");
                    await Frame(w);
                    using var stop=new CancellationTokenSource();
                    using var started=new CountdownEvent(readers.Length);
                    var clients=readers.Select((catalog,index)=>Task.Factory.StartNew(()=>
                    {
                        int n=0;
                        while(!stop.IsCancellationRequested)
                        {
                            int i=(n*31+index)%TimingFixture.Products;
                            if(catalog.FindByBarcode(i.ToString("D12")).Sku!=$"SKU-{i:D6}")throw new InvalidDataException("Scanner result mismatch.");
                            Interlocked.Increment(ref operations);if(n++==0)started.Signal();
                            stop.Token.WaitHandle.WaitOne(100);
                        }
                    },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default)).ToArray();
                    try
                    {
                        if(!started.Wait(TimeSpan.FromSeconds(60)))throw new TimeoutException("Not all readers started.");
                        var tabs=w.GetVisualDescendants().OfType<TabControl>().Single(t=>t.DataContext==vm);
                        Button VisibleButton(string caption)=>w.GetVisualDescendants().OfType<Button>().Single(b=>
                            b.IsEffectivelyVisible && Equals(b.Content,caption));
                        void Click(Button b)=>((IInvokeProvider)(ControlAutomationPeer.CreatePeerForElement(b)
                            ?? throw new InvalidOperationException("Button has no automation peer."))).Invoke();
                        for(int round=0;round<=5;round++)
                        {
                            async Task Timed(string what,double? target,Func<Task> action,Action verify,bool paint=true)
                            {
                                long ops=Interlocked.Read(ref operations);double db=meter.Milliseconds;
                                var queries=new List<QueryTime>();activeQueries.Value=queries;var sw=Stopwatch.StartNew();
                                await action();double before=sw.Elapsed.TotalMilliseconds;if(paint)await Frame(w);
                                var elapsed=sw.Elapsed.TotalMilliseconds;activeQueries.Value=null;verify();
                                rows.Add(new(what,round,elapsed,meter.Milliseconds-db,before,Interlocked.Read(ref operations)-ops,target,queries));
                                Save(false);
                            }
                            tabs.SelectedIndex=0;await Frame(w);
                            await Timed("navigation",150,()=>{tabs.SelectedIndex=1;return Task.CompletedTask;},()=>
                            {if(!w.GetVisualDescendants().OfType<DocumentsView>().Any(v=>v.IsEffectivelyVisible &&
                                v.GetVisualDescendants().OfType<Button>().Any(b=>b.IsEffectivelyVisible && Equals(b.Content,"Обновить"))))throw new InvalidDataException("Documents not displayed.");});
                            tabs.SelectedIndex=0;await Frame(w);string query=round%2==0?"SKU-09":"SKU-08";
                            var box=w.GetVisualDescendants().OfType<TextBox>().Single(b=>b.IsEffectivelyVisible &&
                                AutomationProperties.GetName(b)=="Поиск по каталогу");
                            box.SetCurrentValue(TextBox.TextProperty,query);
                            if(vm.Catalog.Query!=query)throw new InvalidDataException("Search input not bound.");
                            var search=VisibleButton("Найти");
                            await Timed("search",400,async ()=>{Click(search);await Dispatcher.UIThread.InvokeAsync(()=>{},DispatcherPriority.Background);},()=>
                            {if(vm.Catalog.Products.Count!=25||vm.Catalog.PageLabel!="1–25 из 10000"||!vm.Catalog.HasNextPage||!w.GetVisualDescendants().OfType<TextBlock>().Any(x=>x.IsEffectivelyVisible&&x.Text==query+"0000"))throw new InvalidDataException("Fresh SKU result not displayed.");});
                            tabs.SelectedIndex=3;vm.Reports.SelectedReport=vm.Reports.Choices.Single(x=>x.Kind==ReportKind.Turnover);
                            vm.Reports.From=TimingFixture.From;vm.Reports.Until=TimingFixture.To;
                            var prev=vm.Reports.Table;await Frame(w);
                            var generate=VisibleButton("Сформировать");
                            async Task Generate()
                            {
                                var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                void Finished(object? sender,PropertyChangedEventArgs e)
                                {
                                    if(e.PropertyName==nameof(vm.Reports.Busy)&&!vm.Reports.Busy)done.TrySetResult();
                                }
                                vm.Reports.PropertyChanged+=Finished;
                                try{Click(generate);await done.Task.WaitAsync(TimeSpan.FromMinutes(2));}
                                finally{vm.Reports.PropertyChanged-=Finished;}
                            }
                            await Timed("quarter",3000,Generate,()=>
                            {
                                var t=vm.Reports.Table;
                                if(t==null||ReferenceEquals(t,prev)||t.Rows.Count!=100000||t.Totals?[9]!="2000000"||
                                    !w.GetVisualDescendants().OfType<DataGridRow>().Any(x=>x.IsEffectivelyVisible&&ReferenceEquals(x.DataContext,t.Rows[0])))
                                    throw new InvalidDataException("Fresh quarter results not displayed: "+vm.Reports.Error);
                            });
                            if(round is 1 or 3 or 5)
                            {
                                string file=Path.Combine(f.DirectoryPath,$"export-{round}.xlsx");
                                await Timed("excel+write",null,()=>vm.Reports.SaveAsync(ExportFormat.Excel,async data=>{
                                    await ReportFileWriter.SaveAsync(file,stream=>stream.WriteAsync(data.Content));return true;}),()=>{
                                    using var book=ZipFile.OpenRead(file);
                                    if(book.GetEntry("xl/workbook.xml")==null||book.GetEntry("xl/worksheets/sheet1.xml")==null)throw new InvalidDataException("Invalid workbook.");
                                },false);
                                File.Delete(file);
                            }
                        }
                    }
                    finally{stop.Cancel();await Task.WhenAll(clients);}
                    Save(true); life.Shutdown();
                }
                catch(Exception e){Console.Error.WriteLine(e);life.Shutdown(1);}
            })).StartWithClassicDesktopLifetime([]);
    }
    static Task Frame(TopLevel w)
    {
        var t=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.RequestAnimationFrame(_=>w.RequestAnimationFrame(_=>t.TrySetResult()));
        return t.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
