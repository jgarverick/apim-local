// The service behind the Catalog API. It knows nothing about API Management: the gateway in front of it
// checks subscription keys, applies rate limits, and adds the x-apim-subscription header it echoes back.
using OpenTelemetry;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// Traces to the Aspire dashboard, which sets OTEL_EXPORTER_OTLP_ENDPOINT. The gateway passes traceparent on,
// so a request's spans from every service share one trace.
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
    .UseOtlpExporter();
var app = builder.Build();

var items = new[]
{
    new Item(1, "Espresso cup", 6.50m),
    new Item(2, "Pour-over kettle", 42.00m),
    new Item(3, "Burr grinder", 129.00m),
};

app.MapGet("/items", (HttpRequest request) => new
{
    items,
    subscription = request.Headers["x-apim-subscription"].ToString(),
});

app.MapGet("/items/{id:int}", (int id) =>
    items.FirstOrDefault(i => i.Id == id) is { } item ? Results.Ok(item) : Results.NotFound());

app.Run();

record Item(int Id, string Name, decimal Price);
