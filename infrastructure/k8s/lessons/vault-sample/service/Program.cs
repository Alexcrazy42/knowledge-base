using VaultSharp;
using VaultSharp.V1.AuthMethods.Token;
using VaultSharp.Extensions.Configuration;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// ─── Способ 1: читаем connection string НАПРЯМУЮ через VaultSharp ДО builder.Build() ───
// Это нужно, если connection string требуется для AddDbContext/AddDbContextPool,
// который вызывается до Build().
var vaultClient = new VaultClient(new VaultClientSettings(
    "http://localhost:8200",
    new TokenAuthMethodInfo("root")));

// KV v2: mountPoint = "secret", path = "myapp/db"
var secret = await vaultClient.V1.Secrets.KeyValue.V2
    .ReadSecretAsync(path: "myapp/db", mountPoint: "secret");

var connectionString = secret.Data.Data["connectionString"].ToString()!;

Console.WriteLine(connectionString);

// ─── Способ 2: подключаем Vault как источник IConfiguration ───
builder.Configuration.AddVaultConfiguration(
    () => new VaultOptions("http://localhost:8200", "root", reloadOnChange: true, reloadCheckIntervalSeconds: 60),
    "myapp",   // application alias — второй позиционный аргумент
    "secret"); // mount point — третий позиционный аргумент

builder.Services.Configure<DbOptions>(
    builder.Configuration.GetSection("db"));

// обязательно для добавления
builder.Services.AddHostedService<VaultChangeWatcher>();

var app = builder.Build();

// Ручка, показывающая значение ИЗ IConfiguration (через Vault-провайдер)
app.MapGet("/connection-string", (IOptionsMonitor<DbOptions> options) =>
{
    return Results.Ok(new
    {
        connectionString = options.CurrentValue.ConnectionString,
        source = "IConfiguration (VaultSharp.Extensions.Configuration)"
    });
});

// Ручка, показывающая значение, полученное напрямую через VaultSharp
app.MapGet("/connection-string-direct", () =>
    Results.Ok(new
    {
        connectionString,
        source = "VaultSharp direct read before Build()"
    }));

app.Run();

public class DbOptions
{
    public string ConnectionString { get; set; } = "";
}