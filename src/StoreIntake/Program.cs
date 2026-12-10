using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using StoreIntake;

var builder = WebApplication.CreateBuilder(args);
var contentData = Path.Combine(builder.Environment.ContentRootPath, "data");
var directory = builder.Configuration["Intake:Data"]
    ?? (Directory.Exists(contentData) ? contentData : Path.Combine(AppContext.BaseDirectory, "data"));
var state = builder.Configuration["Intake:State"] ?? Path.Combine(builder.Environment.ContentRootPath, "state");
var workers = builder.Configuration.GetValue("Intake:Workers", 1);
if (workers < 1)
    throw new InvalidOperationException("Intake:Workers must be positive.");
var config = JsonSerializer.Deserialize<CapacityConfig>(
    File.ReadAllBytes(Path.Combine(directory, "capacity-config.json")), JsonFormat.Options)
    ?? throw new InvalidDataException("Capacity configuration cannot be null.");
builder.Services.AddSingleton(new CapacityCalendar(config));
builder.Services.AddSingleton(_ => new DecisionJournal(Path.Combine(state, "decisions.json")));
builder.Services.AddSingleton<IntakeService>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHostedService(services => new FileConsumer(
    Path.Combine(directory, "order-messages.json"), workers, services.GetRequiredService<IntakeService>(),
    services.GetRequiredService<ILogger<FileConsumer>>()));

var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();
app.MapGet("/stores/{storeId}/capacity/{date}",
    Results<Ok<CapacityView>, BadRequest<ApiError>, NotFound<ApiError>>
    (string storeId, string date, IntakeService intake) =>
{
    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
        out var shipDate))
        return TypedResults.BadRequest(new ApiError("Use a date in YYYY-MM-DD format."));

    return intake.ReadCapacity(storeId, shipDate) is { } view
        ? TypedResults.Ok(view)
        : TypedResults.NotFound(new ApiError("Unknown store."));
}).WithSummary("Read store capacity for a ship date")
  .WithDescription("Use a ship date in YYYY-MM-DD format.");
await app.RunAsync();

internal sealed record ApiError(string Error);

internal sealed class FileConsumer(string path, int workers, IntakeService intake, ILogger<FileConsumer> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var file = File.OpenRead(path);
        var messages = JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(file, cancellationToken: stoppingToken);
        if (workers == 1)
        {
            await foreach (var message in messages)
            {
                stoppingToken.ThrowIfCancellationRequested();
                Process(message);
            }
        }
        else
        {
            await Parallel.ForEachAsync(messages, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = stoppingToken
            }, (message, _) =>
            {
                Process(message);
                return ValueTask.CompletedTask;
            });
        }
        logger.LogInformation("Input replay complete");
    }

    private void Process(JsonElement message)
    {
        var receipt = intake.Process(message);
        logger.LogInformation("{Receipt}", JsonSerializer.Serialize(receipt, JsonFormat.Options));
    }
}
