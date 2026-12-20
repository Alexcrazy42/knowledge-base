using Consul;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<IConsulClient>(_ =>
    new ConsulClient(c => c.Address = new Uri("http://localhost:8500")));



var app = builder.Build();

var consulClient = new ConsulClient(c =>
    c.Address = new Uri("http://localhost:8500"));

var registration = new AgentServiceRegistration
{
    ID = "service-b-1",
    Name = "service-b",
    Address = "localhost",
    Port = 5002,
    Check = new AgentServiceCheck
    {
        HTTP = "http://host.docker.internal:5002/health",
        Interval = TimeSpan.FromSeconds(10),
        Timeout = TimeSpan.FromSeconds(5),
        DeregisterCriticalServiceAfter = TimeSpan.FromMinutes(1)
    }
};

await consulClient.Agent.ServiceRegister(registration);

app.MapGet("/health", () => Results.Ok(new { status = "Healthy" }));

// Эндпоинт, который демонстрирует обнаружение ServiceA через Consul
app.MapGet("/call-a", async (IConsulClient consul) =>
{
    // Запрашиваем только "здоровые" экземпляры сервиса service-a
    var result = await consul.Health.Service(
        "service-a",        // service
        tag: null,          // tag (null = без фильтрации по тегу)
        passingOnly: true,  // только здоровые экземпляры
        ct: default         // CancellationToken
    );
    var instances = result.Response;

    if (instances is null || instances.Length == 0)
        return Results.Problem("Нет доступных экземпляров service-a");

    var instance = instances[0].Service;
    var url = $"http://{instance.Address}:{instance.Port}/health";

    using var http = new HttpClient();
    var response = await http.GetStringAsync(url);

    return Results.Ok(new
    {
        discoveredService = instance.Service,
        address = $"{instance.Address}:{instance.Port}",
        healthResponse = response
    });
});

app.Run();