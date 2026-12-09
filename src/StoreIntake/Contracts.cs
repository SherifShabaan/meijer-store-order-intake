using System.Text.Json;

namespace StoreIntake;

public sealed record Capacity(int MaxOrders, int MaxItems);
public sealed record Load(long Orders, long Items);
public sealed record Schedule(DateOnly EffectiveFrom, Dictionary<DayOfWeek, Capacity> Days);
public sealed record DateOverride(DateOnly Date, int MaxOrders, int MaxItems, string Reason);
public sealed record ShutOff(DateOnly Date, string Reason);
public sealed record PickupWindow(TimeOnly Start, TimeOnly End);
public sealed record Carrier(string CarrierCode, PickupWindow PickupWindow,
    int FulfillmentBufferMinutes, int StagingBufferMinutes, DateOnly[] BlackoutDates);
public sealed record Store(string StoreId, string TimeZone, string[] Carriers,
    Schedule[] BaseSchedules, DateOverride[] Overrides, ShutOff[] ShutOffs);
public sealed record CapacityConfig(Store[] Stores, Carrier[] Carriers);

public sealed record Item(string Sku, int Qty);
public sealed record OrderPayload(string StoreId, string Carrier, DateOnly ShipDate, Item[] Items);
public sealed record OrderMessage(string MessageId, string Type, string OrderId, int Version,
    DateTimeOffset SentAt, OrderPayload Payload);
public sealed record Reservation(string StoreId, DateOnly ShipDate, long Items);
public sealed record DecisionEvent(string EventId, string Type, string OrderId, int Version,
    string[] Reasons);
public sealed record Receipt(string Status, string? MessageId, DecisionEvent? Decision,
    string? Detail = null);
public sealed record JournalEntry(OrderMessage? Order, Reservation? Accepted, Receipt Receipt);
public sealed record CarrierTimes(string Carrier, bool Available, DateTimeOffset CutoffLocal,
    DateTimeOffset CutoffUtc, DateTimeOffset StagingDeadlineLocal, DateTimeOffset StagingDeadlineUtc);
public sealed record ResolvedCapacity(Capacity Limits, string Source, string? Reason,
    DateOnly? EffectiveFrom);
public sealed record CapacityView(string StoreId, DateOnly Date, string TimeZone,
    ResolvedCapacity Capacity, Load Committed, Load Remaining, CarrierTimes[] Carriers);

public static class JsonFormat
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
