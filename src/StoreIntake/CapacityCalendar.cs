namespace StoreIntake;

public sealed class CapacityCalendar(CapacityConfig config)
{
    private readonly Dictionary<string, Store> stores = config.Stores.ToDictionary(s => s.StoreId);
    private readonly Dictionary<string, Carrier> carriers = config.Carriers.ToDictionary(c => c.CarrierCode);

    public Store? FindStore(string storeId) => stores.GetValueOrDefault(storeId);

    public static ResolvedCapacity Resolve(Store store, DateOnly date)
    {
        var shutOff = store.ShutOffs.SingleOrDefault(entry => entry.Date == date);
        if (shutOff is not null)
            return new(new(0, 0), "shut-off", shutOff.Reason, null);

        var dateOverride = store.Overrides.SingleOrDefault(entry => entry.Date == date);
        if (dateOverride is not null)
            return new(new(dateOverride.MaxOrders, dateOverride.MaxItems), "override", dateOverride.Reason, null);

        var schedule = store.BaseSchedules
            .Where(entry => entry.EffectiveFrom <= date)
            .MaxBy(entry => entry.EffectiveFrom);
        return new(schedule?.Days.GetValueOrDefault(date.DayOfWeek) ?? new(0, 0),
            "base", null, schedule?.EffectiveFrom);
    }

    public CarrierTimes? GetCarrier(Store store, string carrierCode, DateOnly date)
    {
        if (!store.Carriers.Contains(carrierCode) || !carriers.TryGetValue(carrierCode, out var carrier))
            return null;

        var zone = TimeZoneInfo.FindSystemTimeZoneById(store.TimeZone);
        var pickup = date.ToDateTime(carrier.PickupWindow.Start);
        var cutoff = ToStoreTime(pickup.AddMinutes(-carrier.FulfillmentBufferMinutes), zone);
        var staging = ToStoreTime(pickup.AddMinutes(-carrier.StagingBufferMinutes), zone);
        return new(carrierCode, !carrier.BlackoutDates.Contains(date), cutoff, cutoff.ToUniversalTime(),
            staging, staging.ToUniversalTime());
    }

    private static DateTimeOffset ToStoreTime(DateTime local, TimeZoneInfo zone)
    {
        // Use the first valid minute after a gap and the earlier occurrence in a fold.
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(1);

        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(local);
        return new(local, offset);
    }
}
