using System.Text.Json;
using StoreIntake;

var config = JsonSerializer.Deserialize<CapacityConfig>(
    File.ReadAllBytes("data/capacity-config.json"), JsonFormat.Options)!;
var calendar = new CapacityCalendar(config);
var suites = new (string Name, Action Test)[]
{
    ("Sample replay and restart", VerifyReplay),
    ("Concurrent duplicates and contention", VerifyContention),
    ("Versioning and reservation replacement", VerifyReplacement),
    ("Cutoff boundary and all rejection dimensions", VerifyCutoff),
    ("Malformed messages and exclusive journal ownership", VerifyInvalid)
};

var failed = 0;
foreach (var (name, test) in suites)
{
    try
    {
        test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name}: {ex}");
    }
}
return failed == 0 ? 0 : 1;

void VerifyReplay()
{
    var messages = JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllBytes("data/order-messages.json"))!;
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
            Equal(string.Join('|', expected), string.Join('|', messages.Select(input => Outcome(intake.Process(input)))));
        }

        using var reopened = new DecisionJournal(path);
        var restored = new IntakeService(calendar, reopened);
        Equal(new Load(3, 10), restored.ReadCapacity("101", new(2026, 11, 23))!.Committed);
        Equal(new Load(0, 2), restored.ReadCapacity("101", new(2026, 11, 23))!.Remaining);
        Equal("override", restored.ReadCapacity("101", new(2026, 11, 27))!.Capacity.Source);
        Equal("shut-off", restored.ReadCapacity("245", new(2026, 11, 24))!.Capacity.Source);
        Equal(new DateOnly(2026, 11, 30), restored.ReadCapacity("245", new(2026, 11, 30))!.Capacity.EffectiveFrom);
        Equal("duplicate", restored.Process(messages[0]).Status);
        Equal("stale", restored.Process(Message("different-id", "O-1003", 1)).Status);
    });
}

void VerifyContention() => WithJournal(path =>
{
    using var journal = new DecisionJournal(path);
    var intake = new IntakeService(calendar, journal);
    var same = Message("same", "same", qty: 4);
    var results = new Receipt[32];
    Parallel.For(0, results.Length, i =>
        results[i] = intake.Process(i < 8 ? same : Message($"m{i}", $"o{i}", qty: 4,
            carrier: i % 2 == 0 ? "PARCEL" : "LASTMILE")));
    Equal(7, results.Count(result => result.Status == "duplicate"));
    Equal(3, results.Count(result => result.Decision?.Type == "OrderAccepted"));
    Equal(new Load(3, 12), intake.ReadCapacity("101", new(2026, 11, 23))!.Committed);
});

void VerifyReplacement() => WithJournal(path =>
{
    using var journal = new DecisionJournal(path);
    var intake = new IntakeService(calendar, journal);
    Equal("OrderAccepted", Outcome(intake.Process(Message("1", "o", qty: 7))));
    Equal("OrderAccepted", Outcome(intake.Process(Message("2", "o", 2, qty: 12))));
    Equal("NO_ITEM_CAPACITY", Outcome(intake.Process(Message("3", "o", 3, qty: 13))));
    Equal("stale", Outcome(intake.Process(Message("4", "o", 2))));
    Equal(new Load(1, 12), intake.ReadCapacity("101", new(2026, 11, 23))!.Committed);
    Equal("OrderAccepted", Outcome(intake.Process(Message("5", "o", 4, store: "245", date: "2026-11-25"))));
    Equal(new Load(0, 0), intake.ReadCapacity("101", new(2026, 11, 23))!.Committed);
    Equal(new Load(1, 1), intake.ReadCapacity("245", new(2026, 11, 25))!.Committed);
});

void VerifyCutoff() => WithJournal(path =>
{
    using var journal = new DecisionJournal(path);
    var intake = new IntakeService(calendar, journal);
    var carrier = intake.ReadCapacity("101", new(2026, 11, 2))!.Carriers.Single(c => c.Carrier == "PARCEL");
    Equal(TimeSpan.FromHours(-5), carrier.CutoffLocal.Offset);
    Equal(new DateTimeOffset(2026, 11, 2, 16, 30, 0, TimeSpan.Zero), carrier.StagingDeadlineUtc);
    Equal("OrderAccepted", Outcome(intake.Process(Message("1", "o1", date: "2026-11-02",
        sentAt: "2026-11-02T16:00:00Z"))));
    Equal("PAST_CUTOFF", Outcome(intake.Process(Message("2", "o2", date: "2026-11-02",
        sentAt: "2026-11-02T16:00:00.0000001Z"))));
    Equal("NO_ORDER_CAPACITY,NO_ITEM_CAPACITY,PAST_CUTOFF,STORE_SHUT_OFF",
        Outcome(intake.Process(Message("3", "o3", store: "245", date: "2026-11-24",
            sentAt: "2026-11-24T17:01:00Z"))));
    Equal("NO_ITEM_CAPACITY,CARRIER_UNAVAILABLE,PAST_CUTOFF",
        Outcome(intake.Process(Message("4", "o4", date: "2026-11-26", qty: 13,
            sentAt: "2026-11-26T16:01:00Z"))));
    Equal("CARRIER_UNAVAILABLE", Outcome(intake.Process(Message("5", "o5", store: "245", carrier: "LASTMILE"))));
});

void VerifyInvalid() => WithJournal(path =>
{
    using var journal = new DecisionJournal(path);
    var intake = new IntakeService(calendar, journal);
    Equal("invalid", intake.Process(JsonSerializer.SerializeToElement(15)).Status);
    Equal("invalid", intake.Process(JsonSerializer.SerializeToElement(new { })).Status);
    Equal("invalid", intake.Process(Message("missing-offset", "o", sentAt: "2026-11-22T12:00:00")).Status);
    Equal("invalid", intake.Process(Message("bad", "o", qty: 0)).Status);
    Equal("duplicate", intake.Process(Message("bad", "o")).Status);
    Equal("OrderAccepted", Outcome(intake.Process(Message("valid", "o"))));
    try
    {
        using var second = new DecisionJournal(path);
        throw new InvalidOperationException("A second writer acquired the journal.");
    }
    catch (IOException)
    {
        // An independent journal owner cannot take the file lock.
    }
});

static JsonElement Message(string id, string order, int version = 1, int qty = 1, string store = "101",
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

static string Outcome(Receipt receipt) => receipt.Decision switch
{
    { Type: "OrderRejected" } decision => string.Join(',', decision.Reasons),
    { } decision => decision.Type,
    null => receipt.Status
};

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}

static void WithJournal(Action<string> test)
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
