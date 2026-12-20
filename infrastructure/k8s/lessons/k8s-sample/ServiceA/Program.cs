using Serilog;
using Serilog.Events;
using ServiceB;

var logDir = Environment.GetEnvironmentVariable("LOG_DIR") ?? "/app/logs";
Directory.CreateDirectory(logDir);

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, lc) => lc
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(logDir, "service-a-.log"),
        rollingInterval: RollingInterval.Day));

var serviceBUrl = Environment.GetEnvironmentVariable("SERVICE_B_URL") ?? "http://service-b:5000";
builder.Services.AddGrpcClient<Greeter.GreeterClient>(o =>
{
    o.Address = new Uri(serviceBUrl);
});

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/call-grpc", async (Greeter.GreeterClient client, ILogger<Program> logger) =>
{
    logger.LogInformation("HTTP request received, calling ServiceB gRPC at {Url}", serviceBUrl);
    var reply = await client.SayHelloAsync(new HelloRequest { Name = "Service A" });
    logger.LogInformation("ServiceB replied: {Message}", reply.Message);
    return Results.Ok(new { grpcResponse = reply.Message });
});

app.Run();
