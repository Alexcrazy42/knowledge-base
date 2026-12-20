using Consul;
using Winton.Extensions.Configuration.Consul;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// 1. Подключаем Consul KV как источник конфигурации
builder.Configuration.AddConsul(
    "ServiceA/appsettings",
    options =>
    {
        options.ConsulConfigurationOptions = c =>
        {
            c.Address = new Uri("http://localhost:8500");
        };
        options.ReloadOnChange = true; // поддержка горячей перезагрузки
        options.Optional = true;       // не падать, если ключа ещё нет
    });

builder.Services.Configure<FeatureFlags>(
    builder.Configuration.GetSection("featureFlags"));

var app = builder.Build();

// 2. Регистрируем сервис в Consul при старте
var consulClient = new ConsulClient(c =>
    c.Address = new Uri("http://localhost:8500"));

var registration = new AgentServiceRegistration
{
    ID = "service-a-1",
    Name = "service-a",
    Address = "localhost",
    Port = 5001,
    Check = new AgentServiceCheck
    {
        HTTP = "http://host.docker.internal:5001/health",
        Interval = TimeSpan.FromSeconds(10),
        Timeout = TimeSpan.FromSeconds(5),
        DeregisterCriticalServiceAfter = TimeSpan.FromMinutes(1)
    }
};

await consulClient.Agent.ServiceRegister(registration);

// 3. Эндпоинт для health check — Consul будет опрашивать его
app.MapGet("/health", () => Results.Ok(new { status = "Healthy" }));

// 4. Чтение значения из Consul KV (через IConfiguration)
app.MapGet("/config", (IConfiguration config) =>
{
    var discount = config.GetValue<int>("discount:percent");
    return Results.Ok(new { discountPercent = discount });
});

app.MapGet("/feature-flags", (IOptionsMonitor<FeatureFlags> flags) =>
    Results.Ok(new
    {
        enabled = flags.CurrentValue.Enabled,
        maxDiscountPercent = flags.CurrentValue.MaxDiscountPercent,
        bannerText = flags.CurrentValue.BannerText,
        rolloutRate = flags.CurrentValue.RolloutRate
    }));


// 5. Запись значения в Consul KV (для демонстрации)
app.MapPost("/config/{key}/{value}", async (string key, string value) =>
{
    await consulClient.KV.Put(new KVPair($"ServiceA/{key}")
    {
        Value = System.Text.Encoding.UTF8.GetBytes(value)
    });
    return Results.Ok(new { updated = key, value });
});

// 6. При завершении приложения — дерегистрация
app.Lifetime.ApplicationStopping.Register(() =>
{
    consulClient.Agent.ServiceDeregister(registration.ID).GetAwaiter().GetResult();
});

app.Run();

public class FeatureFlags
{
    public bool Enabled { get; set; }
    public int MaxDiscountPercent { get; set; }
    public string BannerText { get; set; } = "";
    public double RolloutRate { get; set; }
}