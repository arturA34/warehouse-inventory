using System.Collections.ObjectModel;
using System.Windows.Input;
using Warehouse.Application;
using Warehouse.Domain;

namespace Warehouse.Desktop.ViewModels;

public sealed record DocumentKindChoice(DocumentKind Kind, string Name);
public sealed record DocumentListItem(StockDocument Document, string Title, string Warehouses, string Status);
public sealed record DocumentMovementRow(string Warehouse, string Product, decimal Quantity, decimal Value);
public sealed record DocumentDraftConflict(StockDocument Document, string Status, IReadOnlyList<DocumentLineDraft> Lines)
{
    public bool CanKeepEdits => Document.Status == DocumentStatus.Draft;
}

public sealed class DocumentLineDraft(Product product, decimal? quantity = null, decimal? unitCost = null)
{
    public string Item => $"{product.Sku} · {product.Name}";
    public Guid ProductId => product.Id;
    public decimal? Quantity { get; set; } = quantity;
    public decimal? UnitCost { get; set; } = unitCost;

    internal DocumentLine ToLine(bool priced) => new(ProductId,
        Quantity ?? throw new WarehouseException(ErrorCode.Validation, "Введите количество в каждой строке."),
        priced ? UnitCost ?? throw new WarehouseException(ErrorCode.Validation, "Введите цену в каждой строке.") : null);
}

public sealed class DocumentsViewModel : OperationViewModel
{
    private readonly DocumentService documents;
    private readonly CatalogService catalog;
    private readonly ReportService reports;
    private readonly Action balancesChanged;
    private readonly bool canReverse;
    private IReadOnlyList<DocumentListItem> entries = [];
    private IReadOnlyList<DocumentMovementRow> history = [];
    private DocumentListItem? selected;
    private DocumentKindChoice? kind;
    private WarehouseSite? source;
    private WarehouseSite? destination;
    private StockDocument? document;
    private DocumentDraftConflict? draftConflict;

    internal DocumentsViewModel(DocumentService documents, CatalogService catalog, ReportService reports,
        bool canManage, bool canReverse, Action balancesChanged)
    {
        this.documents = documents;
        this.catalog = catalog;
        this.reports = reports;
        this.balancesChanged = balancesChanged;
        CanManage = canManage;
        this.canReverse = canReverse;
        Picker = new ProductPickerViewModel(catalog);
        Refresh = new Command(() => Run(() => Reload(document is null ? null : documents.GetDocument(document.Id), preserveEdits: true)));
        UseSavedVersion = new Command(() => Run(() =>
        {
            if (DraftConflict is { } conflict) Open(conflict.Document);
        }));
        KeepDraftEdits = new Command(() => Run(() =>
        {
            if (DraftConflict is not { CanKeepEdits: true } conflict) return;
            document = conflict.Document;
            DraftConflict = null;
            Status = "Правки оставлены в редакторе. Сохраните или проведите документ.";
        }));
        New = new Command(() => Run(() => { if (CanManage) Open(null); }));
        AddLine = new Command(() => Run(AddSelectedProduct));
        RemoveLine = new RemoveDocumentLineCommand(this);
        Save = new Command(() => Run(SaveDraft));
        Post = new Command(() => Run(() =>
        {
            if (!CanPost || document is null) return;
            var posted = documents.Post(document.Id, GetLines(), document);
            ApplySaved(posted, "Документ проведён.");
        }));
        Reverse = new Command(() => Run(() =>
        {
            if (!CanReverse || document is null) return;
            var reversed = documents.Reverse(document.Id);
            ApplySaved(reversed, "Документ сторнирован.");
        }));
        Run(() =>
        {
            Reload(null);
            Open(null);
        });
    }

    public IReadOnlyList<DocumentKindChoice> Kinds { get; } =
    [
        new(DocumentKind.Receipt, "Приход"), new(DocumentKind.Issue, "Расход"),
        new(DocumentKind.Transfer, "Перемещение"), new(DocumentKind.InventorySurplus, "Излишки ревизии"),
        new(DocumentKind.InventoryShortage, "Недостача ревизии")
    ];
    public IReadOnlyList<DocumentKindChoice> NewKinds => Kinds.Take(3).ToArray();
    public IReadOnlyList<WarehouseSite> Warehouses { get; private set; } = [];
    public ObservableCollection<DocumentLineDraft> Lines { get; } = [];
    public ProductPickerViewModel Picker { get; }
    public bool CanManage { get; }
    public bool CanEditHeader => CanManage && document is null;
    public bool CanEdit => CanManage && (document is null || document is { Status: DocumentStatus.Draft, InventoryId: null });
    public bool CanSave => CanEdit && DraftConflict is null;
    public bool CanPost => CanSave && document is not null;
    public bool CanReverse => canReverse && document is { Status: DocumentStatus.Posted };
    private DocumentKind? CurrentKind => document?.Kind ?? Kind?.Kind;
    public bool IsTransfer => CurrentKind == DocumentKind.Transfer;
    public bool HasPrice => CurrentKind is DocumentKind.Receipt or DocumentKind.InventorySurplus;
    public string Heading => document is null ? "Новый документ" :
        $"{Kinds.Single(x => x.Kind == document.Kind).Name} · {StatusName(document.Status)} · № {document.Number?.ToString() ?? "—"}";
    public string WarehouseSummary => document is null ? "" : WarehousePath(document);
    public bool HasDraftConflict => DraftConflict is not null;

    public DocumentDraftConflict? DraftConflict
    {
        get => draftConflict;
        private set
        {
            if (!Set(ref draftConflict, value)) return;
            Notify(nameof(HasDraftConflict));
            Notify(nameof(CanSave));
            Notify(nameof(CanPost));
        }
    }

    public IReadOnlyList<DocumentListItem> Entries { get => entries; private set => Set(ref entries, value); }
    public IReadOnlyList<DocumentMovementRow> History { get => history; private set => Set(ref history, value); }
    public WarehouseSite? Source { get => source; set => Set(ref source, value); }
    public WarehouseSite? Destination { get => destination; set => Set(ref destination, value); }

    public DocumentKindChoice? Kind
    {
        get => kind;
        set
        {
            if (!Set(ref kind, value)) return;
            Notify(nameof(IsTransfer));
            Notify(nameof(HasPrice));
        }
    }

    public DocumentListItem? Selected
    {
        get => selected;
        set
        {
            if (!Set(ref selected, value) || value is null) return;
            Run(() => Open(value.Document));
        }
    }

    public ICommand New { get; }
    public ICommand Refresh { get; }
    public ICommand UseSavedVersion { get; }
    public ICommand KeepDraftEdits { get; }
    public ICommand AddLine { get; }
    public ICommand RemoveLine { get; }
    public ICommand Save { get; }
    public ICommand Post { get; }
    public ICommand Reverse { get; }

    internal void Show(Guid documentId) => Run(() => Reload(documents.GetDocument(documentId)));

    // Акты появляются в журнале, пока на соседней вкладке может быть открыт черновик.
    internal void RefreshJournal() => Run(() => UpdateJournal(documents.List(), document?.Id));

    private void Reload(StockDocument? current, bool preserveEdits = false)
    {
        Warehouses = catalog.Warehouses().OrderBy(site => site.Name).ToArray();
        Notify(nameof(Warehouses));
        var original = document;
        UpdateJournal(documents.List(), current?.Id);
        if (current is null) return;
        if (preserveEdits && original is { Status: DocumentStatus.Draft } && CanEdit && HasUnsavedLines(original))
        {
            DraftConflict = current.Status != original.Status || !current.Lines.SequenceEqual(original.Lines)
                ? new DocumentDraftConflict(current, StatusName(current.Status), ReadLines(current))
                : null;
            return;
        }
        Open(current);
    }

    private bool HasUnsavedLines(StockDocument original) => Lines.Count != original.Lines.Count ||
        Lines.Zip(original.Lines).Any(pair => pair.First.ProductId != pair.Second.ProductId ||
            pair.First.Quantity != pair.Second.Quantity || (HasPrice && pair.First.UnitCost != pair.Second.UnitCost));

    private void UpdateJournal(IEnumerable<StockDocument> items, Guid? selectedId)
    {
        Entries = items.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new DocumentListItem(x, $"{Kinds.Single(k => k.Kind == x.Kind).Name} · № {x.Number?.ToString() ?? "—"}",
                WarehousePath(x), StatusName(x.Status))).ToArray();
        Set(ref selected, Entries.FirstOrDefault(x => x.Document.Id == selectedId), nameof(Selected));
    }

    private DocumentMovementRow[] ReadHistory(Guid id, IEnumerable<DocumentLineDraft> lines)
    {
        var names = lines.ToDictionary(line => line.ProductId, line => line.Item);
        return reports.DocumentMovements(id).Select(row => new DocumentMovementRow(
            WarehouseName(row.Key.WarehouseId), names[row.Key.ProductId], row.Quantity, row.Value)).ToArray();
    }

    private DocumentLineDraft[] ReadLines(StockDocument value) => value.Lines.Select(line =>
        new DocumentLineDraft(catalog.GetProduct(line.ProductId), line.Quantity, line.UnitCost)).ToArray();

    private void Open(StockDocument? value)
    {
        var lineDrafts = value is null ? [] : ReadLines(value);
        var movements = value is null || value.Status == DocumentStatus.Draft ? [] : ReadHistory(value.Id, lineDrafts);

        document = value;
        DraftConflict = null;
        if (value is null) Set(ref selected, null, nameof(Selected));
        Kind = value is null ? Kinds[0] : Kinds.Single(x => x.Kind == value.Kind);
        Source = value is null ? Warehouses.FirstOrDefault(x => x.IsActive) : Warehouses.FirstOrDefault(x => x.Id == value.WarehouseId);
        Destination = value is null ? null : Warehouses.FirstOrDefault(x => x.Id == value.DestinationId);
        Lines.Clear();
        foreach (var line in lineDrafts) Lines.Add(line);
        History = movements;
        NotifyDocumentState();
    }

    private void NotifyDocumentState()
    {
        Notify(nameof(Heading));
        Notify(nameof(WarehouseSummary));
        Notify(nameof(CanEditHeader));
        Notify(nameof(CanEdit));
        Notify(nameof(CanSave));
        Notify(nameof(CanPost));
        Notify(nameof(CanReverse));
        Notify(nameof(IsTransfer));
        Notify(nameof(HasPrice));
    }

    private void AddSelectedProduct()
    {
        if (!CanEdit) return;
        Rules.Require(Picker.Selected is not null, ErrorCode.Validation, "Выберите товар.");
        var product = Picker.Selected!;
        Rules.Require(Lines.All(line => line.ProductId != product.Id), ErrorCode.Duplicate, "Этот товар уже добавлен.");
        Lines.Add(new DocumentLineDraft(product));
    }

    private DocumentLine[] GetLines() => Lines.Select(line => line.ToLine(HasPrice)).ToArray();

    private void SaveDraft()
    {
        if (!CanSave) return;
        if (document is null)
        {
            Rules.Require(Kind is not null && Source is { IsActive: true }, ErrorCode.Validation, "Выберите тип документа и действующий склад.");
            Rules.Require(!IsTransfer || Destination is { IsActive: true } && Destination.Id != Source!.Id,
                ErrorCode.Validation, "Выберите два разных действующих склада.");
        }

        var lines = GetLines();
        var saved = document is { } prior
            ? documents.Edit(prior.Id, lines, prior)
            : documents.Create(Kind!.Kind, Source!.Id, lines, IsTransfer ? Destination!.Id : null);
        ApplySaved(saved, "Черновик сохранён.");
    }

    private void ApplySaved(StockDocument saved, string message)
    {
        // Запись уже зафиксирована. Даже при сбое чтения истории повторять её нельзя.
        document = saved;
        UpdateJournal(Entries.Select(x => x.Document).Where(x => x.Id != saved.Id).Append(saved), saved.Id);
        NotifyDocumentState();
        Status = message;
        if (saved.Status == DocumentStatus.Draft) return;
        History = [];
        balancesChanged();
        History = ReadHistory(saved.Id, Lines);
    }

    private string WarehousePath(StockDocument value) => value.DestinationId is { } target
        ? $"{WarehouseName(value.WarehouseId)} → {WarehouseName(target)}"
        : WarehouseName(value.WarehouseId);

    private string WarehouseName(Guid id) => Warehouses.FirstOrDefault(x => x.Id == id)?.Name ?? id.ToString();

    private static string StatusName(DocumentStatus value) => value switch
    {
        DocumentStatus.Draft => "Черновик",
        DocumentStatus.Posted => "Проведён",
        DocumentStatus.Reversed => "Сторнирован",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private sealed class RemoveDocumentLineCommand(DocumentsViewModel model) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => parameter is DocumentLineDraft;
        public void Execute(object? parameter)
        {
            if (model.CanEdit && parameter is DocumentLineDraft row) model.Lines.Remove(row);
        }
    }
}
