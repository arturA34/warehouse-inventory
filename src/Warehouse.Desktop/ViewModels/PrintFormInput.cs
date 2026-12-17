using Warehouse.Application;

namespace Warehouse.Desktop.ViewModels;

public sealed class PrintFormInput : ViewModel
{
    private DeliveryFormFields delivery = new();
    private InventoryFormFields inventory = new();

    public string? Supplier { get => delivery.Supplier; set => Set(ref delivery, delivery with { Supplier = value }); }
    public string? Recipient { get => delivery.Recipient; set => Set(ref delivery, delivery with { Recipient = value }); }
    public string? DeliveryBasis { get => delivery.Basis; set => Set(ref delivery, delivery with { Basis = value }); }
    public string? Vat { get => delivery.Vat; set => Set(ref delivery, delivery with { Vat = value }); }
    public string? ReleasedBy { get => delivery.ReleasedBy; set => Set(ref delivery, delivery with { ReleasedBy = value }); }
    public string? AcceptedBy { get => delivery.AcceptedBy; set => Set(ref delivery, delivery with { AcceptedBy = value }); }
    public string? Organization { get => inventory.Organization; set => Set(ref inventory, inventory with { Organization = value }); }
    public string? InventoryBasis { get => inventory.Basis; set => Set(ref inventory, inventory with { Basis = value }); }
    public string? Commission { get => inventory.Commission; set => Set(ref inventory, inventory with { Commission = value }); }

    internal DeliveryFormFields Delivery => delivery;
    internal InventoryFormFields Inventory => inventory;

}
