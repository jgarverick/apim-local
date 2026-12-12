// A service that calls the Catalog API through the gateway, the way it would call Azure API Management.
// WithReference(apim, subscription: "local-dev") in the AppHost gives it the gateway's address, which
// service discovery resolves for http://apim, and the subscription key as APIM:SUBSCRIPTION_KEY.
using OpenTelemetry;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// Traces to the Aspire dashboard, which sets OTEL_EXPORTER_OTLP_ENDPOINT. The gateway passes traceparent on,
// so a request's spans from every service share one trace.
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation())
    .UseOtlpExporter();

builder.Services.AddServiceDiscovery();
builder.Services.AddHttpClient("apim", client =>
{
    client.BaseAddress = new Uri("http://apim");
    client.DefaultRequestHeaders.Add("Ocp-Apim-Subscription-Key", builder.Configuration["APIM:SUBSCRIPTION_KEY"]);
}).AddServiceDiscovery();

var app = builder.Build();

app.MapGet("/", async (IHttpClientFactory factory) =>
{
    var response = await factory.CreateClient("apim").GetAsync("/catalog/items");
    var body = await response.Content.ReadAsStringAsync();
    return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
});

app.Run();
