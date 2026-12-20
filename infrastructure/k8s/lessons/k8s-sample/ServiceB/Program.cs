using Serilog;
using Serilog.Events;
using ServiceB.Services;

var logDir = Environment.GetEnvironmentVariable("LOG_DIR") ?? "/app/logs";
Directory.CreateDirectory(logDir);

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, lc) => lc
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(logDir, "service-b-.log"),
        rollingInterval: RollingInterval.Day));

builder.Services.AddGrpc();

var app = builder.Build();

app.MapGrpcService<GreeterService>();
app.MapGet("/", () => "Communication with gRPC endpoints must be made through a gRPC client.");

app.Run();
