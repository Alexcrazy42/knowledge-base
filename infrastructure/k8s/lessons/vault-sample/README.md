# HashiCorp Vault: зачем он нужен и как выбрать между подходами

## 1. Проблема, которую решает Vault

Секреты — пароли от баз данных, API-ключи, TLS-сертификаты, токены — **не должны лежать в Git, в `appsettings.json` или в переменных окружения**. Переменные окружения видны в `/proc/<PID>/environ`, в логах crash-репортов и в конфигурации CI. Kubernetes Secrets по умолчанию хранятся в etcd в base64, то есть **в открытом виде** (base64 — это кодирование, а не шифрование).

**Vault — это централизованное хранилище секретов с шифрованием, аудитом и контролем доступа.** Он решает три задачи, которые не решаются «просто конфигом»:

1. **Где хранить секреты** — зашифрованно, с версионированием и аудитом каждого обращения.
2. **Кто и что может читать** — политики на основе путей, а не «у кого есть доступ к репозиторию».
3. **Как секреты попадают в приложение** — через API, с аутентификацией рабочей нагрузки (AppRole, Kubernetes auth, JWT/OIDC), а не через статический токен в коде.

---

## 2. Ключевые концепции Vault

Прежде чем сравнивать, зафиксируем три понятия, без которых Vault не понять.

### 🔐 Sealing / Unsealing

Vault при старте **запечатан (sealed)**: он не может расшифровать своё хранилище, пока кто-то не предъявит **unseal key**. Это защита от того, что диск с данными украдут и просто прочитают. В **dev-режиме** Vault сразу **unsealed** — удобно для локальной разработки, но **не для production**. В production используют **auto-unseal** через облачный KMS или HSM, чтобы Vault сам «распечатывался» при старте без ручного ввода ключа.

### 🧩 Secrets Engines

Vault — это не «одно хранилище», а **набор движков**, каждый из которых решает свою задачу:

| Движок | Что делает | Когда использовать |
|---|---|---|
| **KV v2** | Статические секреты с версионированием (до 10 версий по умолчанию), мягким удалением и метаданными | Connection strings, API-ключи, пароли — то, что меняется редко и вручную |
| **Database** | **Динамические** credentials: Vault создаёт пользователя БД по запросу, выдаёт его с **lease** (TTL) и **автоматически удаляет** по истечении | Доступ к БД от приложений — пароль живёт минуты/часы, а не годы |
| **Transit** | **Шифрование как сервис**: приложение отправляет plaintext, получает ciphertext, ключ **никогда не покидает Vault** | Шифрование полей в БД, где нельзя хранить мастер-ключ в приложении |
| **PKI** | Выпуск сертификатов по запросу | mTLS между сервисами, краткоживущие сертификаты |
| **SSH** | Выпуск SSH-сертификатов | Доступ к серверам без долгоживущих ключей |

**Главное различие**: KV — **статические** секреты, Database — **динамические**. Динамические credentials — это то, чего нет ни у Kubernetes Secrets, ни у облачных secret manager'ов в таком виде, и это ключевая причина выбирать Vault.

### 🪪 Auth Methods

Приложение должно **аутентифицироваться** в Vault, чтобы получить токен и читать секреты. Основные методы:

- **AppRole** — рекомендован для machine-to-machine: `role_id` + `secret_id`, с возможностью **response wrapping** для безопасной доставки `secret_id`.
- **Kubernetes** — под аутентифицируется через свой **projected service account token**, Vault проверяет его через API кластера. Это решает «secret zero»: поду не нужно хранить никакой секрет, чтобы получить первый токен.
- **JWT/OIDC** — для CI/CD и внешних систем.
- **Token** — только для dev/тестов, **не для production**.

---

## 3. Как Vault используется в .NET: два способа

В .NET есть два взаимодополняющих пути интеграции, и в примере проекта используются оба.

### Способ 1: прямое чтение через `VaultSharp` — до `builder.Build()`

Когда connection string нужен **до** сборки контейнера (например, для `AddDbContext(connectionString)`), `IConfiguration` ещё не готов. Здесь вы читаете секрет напрямую:

```csharp
var vaultClient = new VaultClient(new VaultClientSettings(
    "http://localhost:8200",
    new TokenAuthMethodInfo("root"))); // в production — AppRole

var secret = await vaultClient.V1.Secrets.KeyValue.V2
    .ReadSecretAsync(path: "myapp/db", mountPoint: "secret");

var connectionString = secret.Data.Data["connectionString"].ToString()!;
// builder.Services.AddDbContext<MyDbContext>(o => o.UseSqlServer(connectionString));
```

Этот способ даёт **полный контроль** над моментом чтения и формой данных, но не даёт автоматического обновления: значение прочитано один раз при старте.

### Способ 2: Vault как `IConfigurationProvider` — «живая» конфигурация

Пакет `VaultSharp.Extensions.Configuration` подключает Vault как **источник `IConfiguration`**:

```csharp
builder.Configuration.AddVaultConfiguration(
    () => new VaultOptions("http://localhost:8200", "root",
        reloadOnChange: true, reloadCheckIntervalSeconds: 60),
    "myapp", "secret");

builder.Services.Configure<DbOptions>(builder.Configuration.GetSection("db"));
```

Секрет `secret/myapp/db` с ключом `connectionString` становится доступен как `db:connectionString`. Через `IOptionsMonitor<DbOptions>` приложение получает **типизированный доступ** и автоматически подхватывает изменения.

**Важно**: `IOptionsMonitor` обновляется **не мгновенно**. Фоновая служба `VaultChangeWatcher` опрашивает Vault с интервалом, который задаётся в `reloadCheckIntervalSeconds`. По умолчанию — **5 минут**, но можно уменьшить (например, до 60 секунд). Без регистрации `builder.Services.AddHostedService<VaultChangeWatcher>()` обновления **не будет вообще**.

### 💡 Где какой способ уместен

| Ситуация | Способ |
|---|---|
| Connection string для `AddDbContext` **до** `Build()` | Прямое чтение через `VaultSharp` |
| Секреты, которые должны быть в `IConfiguration` и обновляться | `AddVaultConfiguration` + `IOptionsMonitor<T>` |
| Одноразовое чтение при старте, без hot reload | Прямое чтение через `VaultSharp` (проще) |
| Динамические credentials БД с lease | Прямое чтение через `VaultSharp` Database engine |

---

## 4. Vault vs альтернативы

### 🆚 Kubernetes Secrets

| Критерий | Kubernetes Secrets | Vault |
|---|---|---|
| **Шифрование at rest** | Только если явно включено шифрование etcd; по умолчанию — base64 в etcd | Шифрование **всегда**, ключи управляются Vault'ом |
| **Аудит** | Нет встроенного аудита чтения конкретного Secret'а | **Audit device** фиксирует каждое чтение, запись и операцию с токеном |
| **Ротация** | Вручную или через внешние операторы | **Динамические credentials** с TTL и автоматическим отзывом |
| **Область видимости** | Только поды **этого** кластера | Любые workload'ы: поды, ВМ, bare-metal, CI/CD |
| **Сложность** | Ноль: встроено в k8s | Эксплуатация Vault-кластера (или HCP Vault) |

**Практическое правило**: для **одного кластера k8s** с простыми статическими секретами Kubernetes Secrets + шифрование etcd + RBAC могут быть достаточны. Vault нужен, когда появляется **аудит, ротация, динамические credentials** или **выход за пределы одного кластера**.

### 🆚 AWS Secrets Manager / Azure Key Vault / GCP Secret Manager

| Критерий | Облачные secret manager'ы | Vault |
|---|---|---|
| **Мультиоблачность** | Каждый привязан к своему облаку | **Единая политика** для AWS, Azure, GCP, on-prem |
| **Динамические credentials** | Ограниченно (например, RDS-пароли с ротацией) | **Полноценный Database engine** с произвольными TTL (sub-hour) |
| **Transit / envelope encryption** | Нет (используйте KMS напрямую) | **Transit engine** для шифрования «на лету» |
| **PKI для on-prem + cloud** | Частично (ACM Private CA) | **Централизованный PKI** для всех сред |
| **Операционная нагрузка** | Ноль (managed) | **Высокая** при self-hosted; HCP Vault снижает, но платно |

**Когда облачный secret manager**: приложение **полностью в одном облаке**, нужны **простые статические секреты**, и вы не хотите эксплуатировать Vault. **Когда Vault**: **мультиоблако/гибрид**, нужны **динамические credentials** или **Transit**, или требуется **единая политика** для всех сред.

### 🆚 Consul KV (из предыдущего README)

Consul KV и Vault KV выглядят похоже, но решают разные задачи:

| Критерий | Consul KV | Vault KV |
|---|---|---|
| **Назначение** | Конфигурация и координация рядом с Service Discovery | **Секреты** с шифрованием, аудитом и политиками |
| **Шифрование и аудит** | Нет встроенного аудита каждого чтения; шифрование at rest зависит от бэкенда | **Шифрование всегда + audit log** |
| **Динамические секреты** | Нет | **Database / PKI / SSH engines** |
| **Производительность** | **Выше** для частого чтения несекретной конфигурации | Ниже: шифрование/дешифрование и аудит добавляют задержку |
| **Хранение** | Consul KV держит данные **в памяти** (влияет на RAM) | Integrated Storage хранит **на диске** |

**Вывод**: **несекретную конфигурацию** (фиче-флаги, лимиты, URL) лучше держать в Consul KV / ConfigMap / Azure App Configuration — там, где чтение частое и не нужно шифровать каждый запрос. **Секреты** — в Vault. Смешивать их в одном хранилище — значит либо платить производительностью Vault за каждое чтение флага, либо хранить секреты без аудита в Consul.

### 🆚 SOPS / зашифрованные файлы в Git

SOPS шифрует значения в YAML/JSON **на лету** при коммите, а расшифровка происходит в CI/CD или при деплое. Это **просто** и не требует инфраструктуры, но:

- **Нет динамических секретов** и **ротации** — только статические значения.
- **Нет аудита** — кто и когда читал секрет, не отслеживается.
- **Ключ шифрования** всё равно нужно где-то хранить (KMS, age-ключ).

SOPS хорош как **«до-Vault» решение** или для **небольших команд**, которым не нужны ротация и аудит. Vault — следующий шаг, когда появляются требования к контролю доступа и жизненному циклу секретов.

---

## 5. Когда Vault действительно полезен

| Сценарий | Vault даёт ценность? | Альтернатива |
|---|---|---|
| **Мультиоблако / гибрид** (AWS + on-prem) | **Да** — единая политика и аудит | Нет единой альтернативы «из коробки» |
| **Динамические credentials БД** с TTL | **Да** — Database engine,自动 отзыв | Ручная ротация, облачные rotators (ограниченно) |
| **Аудит доступа к секретам** (кто читал, когда) | **Да** — audit device | Kubernetes audit logs (только API-операции, не чтение значения) |
| **Transit / шифрование полей в БД** | **Да** — ключ не покидает Vault | KMS напрямую (но ключ используется в приложении) |
| **Централизованный PKI** для cloud + on-prem | **Да** | ACM Private CA (частично), самоподписанные сертификаты |
| **Только один кластер k8s, статические секреты** | **Обычно нет** — Kubernetes Secrets + шифрование etcd + ESO достаточно | External Secrets Operator + облачный SM |
| **Простой кэш / быстрая конфигурация** | **Нет** — Vault не для этого | Redis, Consul KV, ConfigMap |
| **Маленькая команда, нет требований к аудиту** | **Часто нет** — SOPS проще | SOPS + KMS/age |

---

## 6. Важные нюансы production-использования

*   **Dev-режим — только для локальной разработки.** `server -dev` хранит данные **в памяти**, сразу unsealed, с фиксированным root-токеном. В production — полноценный Vault с persistent storage (Integrated Storage / Raft), TLS и **auto-unseal** через KMS/HSM.
*   **AppRole вместо root-токена.** Root-токен — это «ключ от всего». Для приложений — **AppRole** с ограниченной политикой; `secret_id` доставляйте через **response wrapping**, а не в переменной окружения.
*   **Kubernetes auth — если приложение в k8s.** Под аутентифицируется своим service account token, Vault проверяет его через API кластера. Никаких статических секретов для «первого входа».
*   **Политики path-based и default-deny.** Права выдаются на конкретные пути (`secret/data/myapp/db`), а не на весь mount. Для KV v2 путь для чтения — `secret/data/...`, для метаданных — `secret/metadata/...` — это частая ошибка в политиках.
*   **Аудит включён с первого дня.** Audit device фиксирует каждое чтение/запись; без него Vault теряет одно из главных преимуществ.
*   **Ротация — автоматическая, где возможно.** Динамические credentials ротируются сами (TTL); статические (KV) — по расписанию или через внешние триггеры.
*   **External Secrets Operator (ESO) для k8s.** Если приложение не должно напрямую ходить в Vault, ESO синхронизирует секреты из Vault в Kubernetes Secrets. Это компромисс: секреты всё ещё попадают в etcd, но **источник правды** — Vault, и доступ к ним контролируется через Vault-политики.

---

## 7. Ключевые выводы

1. **Vault — это не «замена Kubernetes Secrets» и не «замена Consul KV»**. Это **менеджер секретов** с шифрованием, аудитом, политиками и **динамическими credentials**.
2. **KV v2** — для **статических** секретов (connection strings, API-ключи). **Database engine** — для **динамических** credentials БД с TTL и автоматическим отзывом. **Transit** — для шифрования «на лету» без хранения ключа в приложении.
3. **В .NET два пути**: прямое чтение через `VaultSharp` (когда секрет нужен до `Build()`) и `AddVaultConfiguration` + `IOptionsMonitor<T>` (когда нужна «живая» конфигурация с hot reload).
4. **Kubernetes Secrets** просты, но **не дают аудита, ротации и динамических credentials**; по умолчанию хранятся в etcd без шифрования.
5. **Облачные secret manager'ы** (AWS SM, Azure KV, GCP SM) хороши для **одного облака** и статических секретов; Vault сильнее в **мультиоблаке, динамических credentials и Transit**.
6. **Consul KV** — для **несекретной конфигурации** (фиче-флаги, лимиты, URL). **Секреты** — в Vault. Не смешивайте: Vault добавляет шифрование и аудит на каждое чтение, что избыточно для частых несекретных запросов.
7. **Главный критерий выбора**: если вам нужны **аудит, ротация, динамические credentials или единая политика для нескольких сред** — Vault даёт реальную ценность. Если всё живёт в **одном кластере k8s** со статическими секретами и небольшая команда — Kubernetes Secrets + шифрование etcd + ESO могут быть достаточны, а Vault — избыточен по операционной нагрузке.

---

## 8. Команды через docker-compose

```text
docker exec -e VAULT_ADDR=http://127.0.0.1:8200 -e VAULT_TOKEN=root vault vault kv put secret/myapp/db connectionString="Server=localhost;Database=MyDb;User Id=sa;Password=SuperSecret;TrustServerCertificate=True"

docker exec -e VAULT_ADDR=http://127.0.0.1:8200 -e VAULT_TOKEN=root vault vault kv get secret/myapp/db
```

---

## 9. Полезные ссылки

- [HashiCorp Vault — Secrets Engines](https://developer.hashicorp.com/vault/docs/secrets)
- [Vault Database Secrets Engine](https://developer.hashicorp.com/vault/docs/secrets/databases)
- [Retrieve secrets from Vault using C# (VaultSharp)](https://docs.hashicorp.com/vault/tutorials/client-libraries/vault-csharp-client)
- [VaultSharp.Extensions.Configuration (GitHub)](https://github.com/MrZoidberg/VaultSharp.Extensions.Configuration)
- [External Secrets Operator](https://external-secrets.io/)
- [Vault Sealing / Auto-unseal](https://developer.hashicorp.com/vault/docs/concepts/seal)