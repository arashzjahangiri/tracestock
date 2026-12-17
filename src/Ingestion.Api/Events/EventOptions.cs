namespace TraceStock.Ingestion.Api.Events;

// Configuration section "Events": where sales.recorded and stock.changed go (ADR 0017).
internal sealed class EventOptions
{
    public const string SectionName = "Events";

    // Kafka's bootstrap servers. Empty turns the publisher off; the daily tables are still kept,
    // and a later start publishes what is waiting.
    public string BootstrapServers { get; set; } = "";

    public string SalesTopic { get; set; } = "sales.recorded";

    public string StockTopic { get; set; } = "stock.changed";

    // The store whose stock comes from the generated tables gen.opening_stock and gen.receipt
    // (ADR 0013). Empty: no store has stock yet.
    public string GeneratedStockStore { get; set; } = "";

    // Events per publish span and per database update.
    public int ChunkSize { get; set; } = 1000;

    // How often the publisher looks for unpublished days without being woken by an import.
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(30);
}
