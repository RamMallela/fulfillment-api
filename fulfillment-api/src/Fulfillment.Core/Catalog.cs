namespace Fulfillment.Core;

/// <summary>A small starting catalog, the same everywhere the engine runs, so demos and tests agree.</summary>
public static class Catalog
{
    public static readonly IReadOnlyList<InventoryItem> Starter =
    [
        new("LAMP-DESK-LED", "LED desk lamp", 10, 0, 1),
        new("MUG-CER-12", "Ceramic mug, 12 oz", 120, 0, 1),
        new("BTL-STEEL-750", "Steel water bottle, 750 ml", 60, 0, 1),
        new("TEE-ORG-M", "Organic cotton tee, M", 80, 0, 1),
        new("NB-A5-DOT", "A5 dot-grid notebook", 200, 0, 1),
        new("HDPH-WL-01", "Wireless headphones", 25, 0, 1),
        new("KB-MECH-TKL", "Mechanical keyboard", 15, 0, 1),
        new("PLANT-POT-6", "Ceramic plant pot, 6 in", 40, 0, 1),
    ];

    public static InMemoryStore Seeded(InMemoryStoreOptions? options = null)
    {
        var store = new InMemoryStore(options);
        foreach (var item in Starter) store.Seed(item);
        return store;
    }
}
