using System.Text.Json.Serialization;
using Giro.Api.Endpoints;
using Giro.Api.Middleware;
using Giro.Application;
using Giro.Infrastructure;
using Giro.Infrastructure.Persistence;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

var app = builder.Build();

app.UseExceptionHandler();

var enableApiDocs = app.Environment.IsDevelopment()
    || app.Configuration.GetValue<bool>("Features:EnableApiDocs");

if (enableApiDocs)
{
    app.MapOpenApi();
    app.MapScalarApiReference(options =>
    {
        options.WithTitle("Giro — Event-Driven AI Sales & Booking API");
    });
}

var autoEnsureDatabase = app.Environment.IsDevelopment()
    || app.Configuration.GetValue<bool>("Database:AutoEnsureCreated");

if (autoEnsureDatabase)
{
    // Ensure PostgreSQL schema is ready on startup (dev / fresh cloud DB).
    await EnsureDatabaseCreatedAsync(app);
}

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new
{
    service = "Giro API",
    description = "Event-driven multi-enterprise AI sales & booking representative powered by Gemini AI Studio",
    docs = "/scalar/v1",
    health = "/health"
}));

app.MapEnterpriseEndpoints();
app.MapOfferingEndpoints();
app.MapAgentChatEndpoints();
app.MapOrderEndpoints();
app.MapPaymentWebhookEndpoints();

app.Run();

static async Task EnsureDatabaseCreatedAsync(WebApplication app)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GiroDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

    for (var attempt = 1; attempt <= 5; attempt++)
    {
        try
        {
            await db.Database.EnsureCreatedAsync();
            logger.LogInformation("Database schema verified.");
            return;
        }
        catch (Exception ex) when (attempt < 5)
        {
            logger.LogWarning(ex, "Database not ready yet (attempt {Attempt}/5); retrying in 3s...", attempt);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }
}
