using System.Text.Json;
using StoreIntake;
using Xunit;

namespace StoreIntake.Checks;

public sealed class IntakeTests
{
    private readonly CapacityCalendar calendar = new(JsonSerializer.Deserialize<CapacityConfig>(
        File.ReadAllBytes(FixturePath("capacity-config.json")), JsonFormat.Options)!);

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "data", name);

    [Theory]
    [InlineData("101", 2026, 11, 27, "override", 5, 20)]
    [InlineData("245", 2026, 11, 24, "shut-off", 0, 0)]
    [InlineData("245", 2026, 11, 25, "base", 10, 40)]
    [InlineData("245", 2026, 11, 30, "base", 4, 10)]
    [InlineData("101", 2026, 11, 29, "base", 0, 0)]
    public void Capacity_follows_the_effective_schedule_and_date_precedence(
        string storeId, int year, int month, int day, string source, int maxOrders, int maxItems)
    {
        var store = Assert.IsType<Store>(calendar.FindStore(storeId));
        var resolved = CapacityCalendar.Resolve(store, new(year, month, day));
        Assert.Equal(source, resolved.Source);
        Assert.Equal(new Capacity(maxOrders, maxItems), resolved.Limits);
    }

    [Theory]
    [InlineData("101", 10, 30, true, -4, 15)]
    [InlineData("101", 11, 2, true, -5, 16)]
    [InlineData("101", 11, 26, false, -5, 16)]
    [InlineData("245", 11, 25, true, -6, 17)]
    public void Carrier_deadlines_use_the_store_offset_and_report_blackouts(
        string storeId, int month, int day, bool available, int offsetHours, int cutoffUtcHour)
    {
        var store = Assert.IsType<Store>(calendar.FindStore(storeId));
        var times = Assert.IsType<CarrierTimes>(calendar.GetCarrier(store, "PARCEL", new(2026, month, day)));
        var offset = TimeSpan.FromHours(offsetHours);
        Assert.Equal(available, times.Available);
        Assert.Equal(new TimeOnly(11, 0), TimeOnly.FromDateTime(times.CutoffLocal.DateTime));
        Assert.Equal(offset, times.CutoffLocal.Offset);
        Assert.Equal(new DateTimeOffset(2026, month, day, cutoffUtcHour, 0, 0, TimeSpan.Zero), times.CutoffUtc);
        Assert.Equal(new TimeOnly(11, 30), TimeOnly.FromDateTime(times.StagingDeadlineLocal.DateTime));
        Assert.Equal(offset, times.StagingDeadlineLocal.Offset);
        Assert.Equal(new DateTimeOffset(2026, month, day, cutoffUtcHour, 30, 0, TimeSpan.Zero),
            times.StagingDeadlineUtc);
    }

    [Fact]
    public void Sample_replay_preserves_order_and_recovers_on_restart()
    {
        var messages = JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllBytes(FixturePath("order-messages.json")))!;
        WithJournal(path =>
        {
            using (var journal = new DecisionJournal(path))
            {
                var intake = new IntakeService(calendar, journal);
                string[] expected =
                [
                    "OrderAccepted", "duplicate", "OrderAccepted", "stale", "OrderAccepted",
                    "NO_ORDER_CAPACITY", "PAST_CUTOFF", "NO_ORDER_CAPACITY,NO_ITEM_CAPACITY,STORE_SHUT_OFF",
                    "OrderAccepted", "CARRIER_UNAVAILABLE", "PAST_CUTOFF", "OrderAccepted",
                    "NO_ITEM_CAPACITY", "OrderAccepted", "invalid", "NO_ORDER_CAPACITY,NO_ITEM_CAPACITY"
                ];
                Assert.Equal(string.Join('|', expected), string.Join('|', messages.Select(input => Outcome(intake.Process(input)))));
            }

            using var reopened = new DecisionJournal(path);
            var restored = new IntakeService(calendar, reopened);
            Assert.Equal(new Load(3, 10), restored.ReadCapacity("101", new(2026, 11, 23))!.Committed);
            Assert.Equal(new Load(0, 2), restored.ReadCapacity("101", new(2026, 11, 23))!.Remaining);
            Assert.Equal("override", restored.ReadCapacity("101", new(2026, 11, 27))!.Capacity.Source);
            Assert.Equal("shut-off", restored.ReadCapacity("245", new(2026, 11, 24))!.Capacity.Source);
            Assert.Equal(new DateOnly(2026, 11, 30), restored.ReadCapacity("245", new(2026, 11, 30))!.Capacity.EffectiveFrom);
            Assert.Equal("duplicate", restored.Process(messages[0]).Status);
            Assert.Equal("stale", restored.Process(Message("different-id", "O-1003", 1)).Status);
        });
    }

    [Fact]
    public void Concurrent_duplicates_and_carriers_share_capacity() => WithJournal(path =>
    {
        using var journal = new DecisionJournal(path);
        var intake = new IntakeService(calendar, journal);
        var same = Message("same", "same", qty: 4);
        var results = new Receipt[32];
        Parallel.For(0, results.Length, i =>
            results[i] = intake.Process(i < 8 ? same : Message($"m{i}", $"o{i}", qty: 4,
                carrier: i % 2 == 0 ? "PARCEL" : "LASTMILE")));
        Assert.Equal(7, results.Count(result => result.Status == "duplicate"));
        Assert.Equal(3, results.Count(result => result.Decision?.Type == "OrderAccepted"));
        Assert.Equal(new Load(3, 12), intake.ReadCapacity("101", new(2026, 11, 23))!.Committed);
    });

    [Fact]
    public void New_versions_replace_or_move_only_accepted_reservations() => WithJournal(path =>
    {
        using var journal = new DecisionJournal(path);
        var intake = new IntakeService(calendar, journal);
        Assert.Equal("OrderAccepted", Outcome(intake.Process(Message("1", "o", qty: 7))));
        Assert.Equal("OrderAccepted", Outcome(intake.Process(Message("2", "o", 2, qty: 12))));
        Assert.Equal("NO_ITEM_CAPACITY", Outcome(intake.Process(Message("3", "o", 3, qty: 13))));
        Assert.Equal("stale", Outcome(intake.Process(Message("4", "o", 2))));
        Assert.Equal(new Load(1, 12), intake.ReadCapacity("101", new(2026, 11, 23))!.Committed);
        Assert.Equal("OrderAccepted", Outcome(intake.Process(Message("5", "o", 4, store: "245", date: "2026-11-25"))));
        Assert.Equal(new Load(0, 0), intake.ReadCapacity("101", new(2026, 11, 23))!.Committed);
        Assert.Equal(new Load(1, 1), intake.ReadCapacity("245", new(2026, 11, 25))!.Committed);
    });

    [Fact]
    public void Cutoff_boundary_and_rejections_include_all_applicable_reasons() => WithJournal(path =>
    {
        using var journal = new DecisionJournal(path);
        var intake = new IntakeService(calendar, journal);
        var carrier = intake.ReadCapacity("101", new(2026, 11, 2))!.Carriers.Single(c => c.Carrier == "PARCEL");
        Assert.Equal(TimeSpan.FromHours(-5), carrier.CutoffLocal.Offset);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 16, 30, 0, TimeSpan.Zero), carrier.StagingDeadlineUtc);
        Assert.Equal("OrderAccepted", Outcome(intake.Process(Message("1", "o1", date: "2026-11-02",
            sentAt: "2026-11-02T16:00:00Z"))));
        Assert.Equal("PAST_CUTOFF", Outcome(intake.Process(Message("2", "o2", date: "2026-11-02",
            sentAt: "2026-11-02T16:00:00.0000001Z"))));
        Assert.Equal("NO_ORDER_CAPACITY,NO_ITEM_CAPACITY,PAST_CUTOFF,STORE_SHUT_OFF",
            Outcome(intake.Process(Message("3", "o3", store: "245", date: "2026-11-24",
                sentAt: "2026-11-24T17:01:00Z"))));
        Assert.Equal("NO_ITEM_CAPACITY,CARRIER_UNAVAILABLE,PAST_CUTOFF",
            Outcome(intake.Process(Message("4", "o4", date: "2026-11-26", qty: 13,
                sentAt: "2026-11-26T16:01:00Z"))));
        Assert.Equal("CARRIER_UNAVAILABLE", Outcome(intake.Process(Message("5", "o5", store: "245", carrier: "LASTMILE"))));
    });

    [Fact]
    public void Malformed_messages_are_quarantined_and_journal_has_one_owner() => WithJournal(path =>
    {
        using var journal = new DecisionJournal(path);
        var intake = new IntakeService(calendar, journal);
        Assert.Equal("invalid", intake.Process(JsonSerializer.SerializeToElement(15)).Status);
        Assert.Equal("invalid", intake.Process(JsonSerializer.SerializeToElement(new { })).Status);
        Assert.Equal("invalid", intake.Process(Message("missing-offset", "o", sentAt: "2026-11-22T12:00:00")).Status);
        Assert.Equal("invalid", intake.Process(Message("bad", "o", qty: 0)).Status);
        Assert.Equal("duplicate", intake.Process(Message("bad", "o")).Status);
        Assert.Equal("OrderAccepted", Outcome(intake.Process(Message("valid", "o"))));
        Assert.ThrowsAny<IOException>(() => { using var second = new DecisionJournal(path); });
    });

    private static JsonElement Message(string id, string order, int version = 1, int qty = 1, string store = "101",
        string date = "2026-11-23", string carrier = "PARCEL", string sentAt = "2026-11-22T12:00:00Z") =>
        JsonSerializer.SerializeToElement(new
        {
            messageId = id,
            orderId = order,
            type = version == 1 ? "OrderCreated" : "OrderUpdated",
            version,
            sentAt,
            payload = new { storeId = store, carrier, shipDate = date, items = new[] { new { sku = "sku", qty } } }
        });

    private static string Outcome(Receipt receipt) => receipt.Decision switch
    {
        { Type: "OrderRejected" } decision => string.Join(',', decision.Reasons),
        { } decision => decision.Type,
        null => receipt.Status
    };

    private static void WithJournal(Action<string> test)
    {
        var directory = Directory.CreateTempSubdirectory("store-intake-");
        try
        {
            test(Path.Combine(directory.FullName, "decisions.json"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
