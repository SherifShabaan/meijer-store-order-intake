using System.Text.Json;

namespace StoreIntake;

public sealed class IntakeService
{
    private readonly object gate = new();
    private readonly CapacityCalendar calendar;
    private readonly DecisionJournal journal;
    private readonly Dictionary<string, int> versions = new();
    private readonly Dictionary<string, Reservation> reservations = new();
    private readonly HashSet<string> seen = new();

    public IntakeService(CapacityCalendar calendar, DecisionJournal journal)
    {
        this.calendar = calendar;
        this.journal = journal;
        foreach (var entry in journal.Entries)
            Apply(entry);
    }

    public Receipt Process(JsonElement input)
    {
        OrderMessage? message;
        try
        {
            message = input.Deserialize<OrderMessage>(JsonFormat.Options);
        }
        catch (JsonException)
        {
            message = null;
        }

        var messageId = ReadString(input, "messageId");
        messageId = string.IsNullOrWhiteSpace(messageId) ? null : messageId;
        var sentAt = ReadString(input, "sentAt");
        lock (gate)
        {
            if (messageId is not null && seen.Contains(messageId))
                return new("duplicate", messageId, null);

            var validation = Validate(message, sentAt);
            if (validation is not null)
                return Save(new(message, null, new("invalid", messageId, null, validation)));

            var order = message!;
            if (order.Version <= versions.GetValueOrDefault(order.OrderId))
                return Save(new(order, null, new("stale", messageId, null)));

            var payload = order.Payload;
            var store = calendar.FindStore(payload.StoreId)!;
            var capacity = CapacityCalendar.Resolve(store, payload.ShipDate);
            var carrier = calendar.GetCarrier(store, payload.Carrier, payload.ShipDate);
            var load = GetLoad(payload.StoreId, payload.ShipDate, order.OrderId);
            var quantity = payload.Items.Sum(item => (long)item.Qty);

            var reasons = new List<string>();
            if (load.Orders + 1 > capacity.Limits.MaxOrders)
                reasons.Add("NO_ORDER_CAPACITY");
            if (load.Items + quantity > capacity.Limits.MaxItems)
                reasons.Add("NO_ITEM_CAPACITY");
            if (carrier is not { Available: true })
                reasons.Add("CARRIER_UNAVAILABLE");
            if (carrier is not null && order.SentAt > carrier.CutoffUtc)
                reasons.Add("PAST_CUTOFF");
            if (capacity.Source == "shut-off")
                reasons.Add("STORE_SHUT_OFF");

            var accepted = reasons.Count == 0;
            var decision = new DecisionEvent(order.MessageId,
                accepted ? "OrderAccepted" : "OrderRejected", order.OrderId, order.Version, reasons.ToArray());
            var reservation = accepted ? new Reservation(payload.StoreId, payload.ShipDate, quantity) : null;
            return Save(new(order, reservation, new("decided", messageId, decision)));
        }
    }

    public CapacityView? ReadCapacity(string storeId, DateOnly date)
    {
        var store = calendar.FindStore(storeId);
        if (store is null)
            return null;

        var capacity = CapacityCalendar.Resolve(store, date);
        var carriers = store.Carriers.Select(code => calendar.GetCarrier(store, code, date))
            .OfType<CarrierTimes>().ToArray();
        lock (gate)
        {
            var load = GetLoad(storeId, date);
            var remaining = new Load(Math.Max(0, capacity.Limits.MaxOrders - load.Orders),
                Math.Max(0, capacity.Limits.MaxItems - load.Items));
            return new(storeId, date, store.TimeZone, capacity, load, remaining, carriers);
        }
    }

    private Load GetLoad(string storeId, DateOnly date, string? excludingOrder = null)
    {
        long orders = 0;
        long items = 0;
        foreach (var (orderId, reservation) in reservations)
        {
            if (orderId == excludingOrder || reservation.StoreId != storeId || reservation.ShipDate != date)
                continue;
            orders++;
            items += reservation.Items;
        }
        return new(orders, items);
    }

    private Receipt Save(JournalEntry entry)
    {
        journal.Commit(entry);
        Apply(entry);
        return entry.Receipt;
    }

    private void Apply(JournalEntry entry)
    {
        if (entry.Receipt.MessageId is { } messageId)
            seen.Add(messageId);
        if (entry.Receipt.Decision is not { } decision)
            return;

        versions[decision.OrderId] = decision.Version;
        if (entry.Accepted is { } reservation)
            reservations[decision.OrderId] = reservation;
    }

    private string? Validate(OrderMessage? message, string? sentAt)
    {
        if (message is null || string.IsNullOrWhiteSpace(message.MessageId) ||
            string.IsNullOrWhiteSpace(message.OrderId) || message.Version < 1 ||
            message.Type is not ("OrderCreated" or "OrderUpdated") || !HasExplicitOffset(sentAt) ||
            message.Payload is not { } payload)
            return "Missing or invalid message envelope.";

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(payload.StoreId) || calendar.FindStore(payload.StoreId) is null)
            errors.Add("Unknown store.");
        if (string.IsNullOrWhiteSpace(payload.Carrier) || payload.ShipDate == default)
            errors.Add("Missing carrier or ship date.");
        if (payload.Items is not { Length: > 0 } ||
            payload.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Sku) || item.Qty <= 0))
            errors.Add("Each order must contain items with a SKU and positive quantity.");
        return errors.Count == 0 ? null : string.Join(" ", errors);
    }

    private static bool HasExplicitOffset(string? sentAt) =>
        sentAt is { Length: >= 20 } &&
        (sentAt.EndsWith('Z') || (sentAt[^6] is '+' or '-' && sentAt[^3] == ':'));

    private static string? ReadString(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return null;

        // Use the same case-insensitive, last-property convention as the JSON deserializer.
        var property = input.EnumerateObject().LastOrDefault(
            property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase));
        return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
    }
}
