# k8s-sample: HTTP → gRPC + Filebeat sidecar → ELK

opencode -s ses_d6b376d2fffeJP8CiYTYkZHA82

Два ASP.NET Core сервиса на .NET 8 в minikube (`namespace: default`):

- **Service A** — HTTP API на `:8080`, вызывает Service B по gRPC.
- **Service B** — gRPC-сервер на `:5000` (HTTP/2 без TLS).
- В каждом поде второй контейнер — **Filebeat**, читает лог-файл сервиса из общего `emptyDir` и шлёт документы в Elasticsearch (`namespace: elk`).

## Что где лежит

```
k8s-sample/
├─ ServiceA/
│  ├─ Program.cs                 # /health, /call-grpc, gRPC-клиент, Serilog
│  ├─ ServiceA.csproj            # net8.0, Grpc.Net.Client + ClientFactory, Serilog
│  ├─ appsettings.json           # Kestrel :8080
│  ├─ Protos/greet.proto         # csharp_namespace = ServiceB, GrpcServices=Client
│  ├─ Dockerfile
│  └─ .dockerignore
├─ ServiceB/
│  ├─ Program.cs                 # MapGrpcService, Serilog, без UseHttpsRedirection
│  ├─ Services/GreeterService.cs # SayHello → "Hello from Service B, {Name}!"
│  ├─ ServiceB.csproj            # net8.0, Grpc.AspNetCore, Serilog
│  ├─ appsettings.json           # Kestrel Endpoints.Grpc: http://0.0.0.0:5000, Protocols=Http2
│  ├─ Protos/greet.proto         # GrpcServices=Server
│  ├─ Dockerfile
│  └─ .dockerignore
├─ k8s/
│  ├─ filebeat-configmap.yaml    # filebeat.yml с filestream input → Elasticsearch
│  ├─ service-a.yaml             # Deployment (service-a + filebeat) + Service :80
│  └─ service-b.yaml             # Deployment (service-b + filebeat) + Service :5000
├─ elk/
│  ├─ elasticsearch-values.yaml  # рабочие values для helm-релиза elasticsearch
│  ├─ kibana-values.yaml         # Kibana → http://elasticsearch-master:9200
│  └─ es-index-template.json     # шаблон для filebeat-*: service=keyword, replicas=0
└─ README.md
```

## Запуск с нуля

Команды выполняются из корня `k8s-sample/`. Нужны установленные `minikube`, `kubectl`, `helm`, `docker`. Шаги идут строго по порядку; подводные камни подробно разобраны в разделах ниже.

### 1. Кластер

```bash
minikube start
```

Поднимает (или будит) локальный кластер — дальше всё ставится в него.

### 2. Helm-репозиторий Elastic

```bash
helm repo add elastic https://helm.elastic.co
helm repo update
```

Откуда брать чарты `elasticsearch` и `kibana` версии 8.5.1.

### 3. Elasticsearch и Kibana: первый запуск (HTTPS)

Сначала поднимаем ES в дефолтном HTTPS-режиме — так работает `--wait`, и так Kibana-хук сможет создать service-account token.

```bash
helm upgrade --install elasticsearch elastic/elasticsearch -n elk --create-namespace \
  --set replicas=1 \
  --set resources.requests.memory=1Gi \
  --set resources.limits.memory=2Gi \
  --set volumeClaimTemplate.resources.requests.storage=5Gi \
  --set secret.password=2QX3gzWqpvF75OtA \
  --wait --timeout 5m
```

- `-n elk --create-namespace` — ELK живёт в отдельном namespace.
- `replicas=1` — однонодовый кластер.
- `resources` и `storage: 5Gi` — чтобы влезло в minikube и совпало с `elk/elasticsearch-values.yaml` (иначе следующий апдейт упадёт на immutable `volumeClaimTemplates`).
- `secret.password` — фиксируем пароль `elastic`, иначе чарт сгенерирует случайный.
- `--wait` — ждём, пока ES станет Ready.

```bash
helm upgrade --install kibana elastic/kibana -n elk --wait --timeout 5m
```

Ставит Kibana с дефолтным `https://elasticsearch-master:9200`. Pre-install hook создаёт токен для Kibana (этот скрипт умеет ходить только по HTTPS, поэтому Kibana ставится до перевода ES на HTTP).

### 4. Перевод ELK на HTTP

```bash
helm upgrade elasticsearch elastic/elasticsearch -n elk -f elk/elasticsearch-values.yaml
```

- `protocol: http` — probe и внутренние URL становятся http.
- **Без `--wait`**: под временно поднимется с HTTPS-листенером, а probe уже ходит по http, поэтому Ready он станет только после патча ниже.
- Всегда передаём полный `-f elk/elasticsearch-values.yaml`: иначе чарт перерендерит `volumeClaimTemplates` и апдейт StatefulSet упадёт на immutable-поле.

```bash
kubectl patch statefulset elasticsearch-master -n elk --type=strategic -p '{"spec":{"template":{"spec":{"containers":[{"name":"elasticsearch","env":[{"name":"xpack.security.http.ssl.enabled","value":"false"}]}]}}}}'
```

Отключает **только HTTP TLS**. Transport TLS остаётся включённым — без него ES 8.5.1 не проходит bootstrap check.

```bash
kubectl rollout status statefulset/elasticsearch-master -n elk --timeout=180s
```

Ждём, пока под перезапустится и станет Ready.

```bash
helm upgrade kibana elastic/kibana -n elk --no-hooks --wait --timeout 5m -f elk/kibana-values.yaml
```

Переводит Kibana на `http://elasticsearch-master:9200`. `--no-hooks` пропускает pre-upgrade hook, который жёстко ходит по https; токен уже создан на шаге 3.

### 5. Шаблон индекса Filebeat (до первого запуска сервисов)

Нужен, чтобы поле `service` было `keyword` и индекс не висел `yellow`. Делается один раз **до** деплоя сервисов.

Терминал A:

```bash
kubectl port-forward -n elk service/elasticsearch-master 9200:9200
```

Терминал B (из корня `k8s-sample/`):

```bash
curl -u elastic:2QX3gzWqpvF75OtA -X PUT \
  -H "Content-Type: application/json" \
  --data-binary @elk/es-index-template.json \
  http://127.0.0.1:9200/_index_template/filebeat-custom
```

Ожидаемый ответ: `{"acknowledged":true}`. Порт-форвард из терминала A можно оставить открытым — он ещё пригодится для проверки.

### 6. Сборка образов в Docker minikube

Образы должны попасть именно в Docker-демон minikube, а не Docker Desktop.

PowerShell:

```powershell
minikube docker-env --shell powershell | Invoke-Expression
docker build -t service-a:latest ./ServiceA
docker build -t service-b:latest ./ServiceB
```

Bash / WSL / Git Bash:

```bash
eval $(minikube docker-env)
docker build -t service-a:latest ./ServiceA
docker build -t service-b:latest ./ServiceB
```

`minikube docker-env` переключает текущий терминал на Docker внутри minikube; `docker build` собирает образы `service-a` и `service-b`, которые поды возьмут локально (`imagePullPolicy: IfNotPresent`).

### 7. Деплой сервисов

```bash
kubectl apply -f k8s/
```

Создаёт ConfigMap `filebeat-config`, Deployment'ы и Service'ы `service-a` / `service-b`.

```bash
kubectl rollout status deployment/service-a --timeout=180s
kubectl rollout status deployment/service-b --timeout=180s
kubectl get pods
```

Ждём раскатки и проверяем: оба пода должны быть `2/2 Running` (приложение + Filebeat).

### 8. Проверка

Терминал C:

```bash
kubectl port-forward service/service-a 8081:80
```

Терминал D:

```bash
kubectl port-forward -n elk service/kibana-kibana 5601:5601
```

Дёргаем сервисы:

```bash
curl http://127.0.0.1:8081/health
curl http://127.0.0.1:8081/call-grpc
```

Ожидаемо: `{"status":"ok"}` и `{"grpcResponse":"Hello from Service B, Service A!"}`.

Проверяем, что логи доехали до ES (порт 9200 из шага 5):

```bash
curl -u elastic:2QX3gzWqpvF75OtA "http://127.0.0.1:9200/_search?q=service:service-a&size=0"
curl -u elastic:2QX3gzWqpvF75OtA "http://127.0.0.1:9200/_search?q=service:service-b&size=0"
```

Документы появляются через несколько секунд после вызова `/call-grpc`.

Kibana в браузере: http://localhost:5601, логин `elastic` / `2QX3gzWqpvF75OtA`. Создать Data View `filebeat-*` с полем `@timestamp` и фильтровать в Discover: `service : "service-a"` или `service : "service-b"`.

### 9. Изменение кода: как доставить новую версию в кластер

В кластер едет только Docker-образ, исходники в поды не монтируются. Deployment'ы используют `image: service-a:latest` / `service-b:latest` и `imagePullPolicy: IfNotPresent`, поэтому схема такая: пересобрать образ в Docker-демоне minikube → пересоздать поды, чтобы они подняли новый контейнер. Никуда пушить образ не нужно, registry не участвует.

#### Изменился код Service A

1. В том терминале, где будешь собирать, переключи Docker на демон minikube (в каждом новом терминале это нужно повторять):

```powershell
minikube docker-env --shell powershell | Invoke-Expression
```

или в bash:

```bash
eval $(minikube docker-env)
```

Без этого `docker build` уйдёт в Docker Desktop, и поды не увидят новый образ.

2. Пересобери образ:

```powershell
docker build -t service-a:latest ./ServiceA
```

Dockerfile multi-stage сам выполняет `dotnet publish` внутри контейнера. Результат сборки — новый образ с тем же тегом `service-a:latest`; он заменяет старый образ в daemon minikube (старый образ остаётся висеть без тега, это нормально).

3. Перезапусти Deployment:

```bash
kubectl rollout restart deployment/service-a
```

`rollout restart` меняет аннотацию в pod template → создаётся новый ReplicaSet → новые поды стартуют с новым образом, старые завершаются. Без этого уже запущенный под продолжит работать со старым контейнером, даже если образ на диске уже обновился.

4. Дождись замены подов и проверь:

```bash
kubectl rollout status deployment/service-a --timeout=180s
kubectl get pods
kubectl logs deployment/service-a -c service-a --tail=50
curl http://127.0.0.1:8081/call-grpc
```

`kubectl get pods` должен показать новый под с `2/2 Running`, а `kubectl logs` — логи уже новой версии.

#### Изменился код Service B

То же самое с другим именем:

```powershell
docker build -t service-b:latest ./ServiceB
```

```bash
kubectl rollout restart deployment/service-b
kubectl rollout status deployment/service-b --timeout=180s
kubectl get pods
kubectl logs deployment/service-b -c service-b --tail=50
```

Проверять изменение лучше через Service A: `curl http://127.0.0.1:8081/call-grpc` — Service A сходит по gRPC в новый под Service B.

#### Менялись оба сервиса

Собери оба образа и перезапусти оба Deployment одной командой:

```bash
kubectl rollout restart deployment/service-a deployment/service-b
kubectl rollout status deployment/service-a --timeout=180s
kubectl rollout status deployment/service-b --timeout=180s
```

#### Изменился gRPC-контракт (`greet.proto`)

`greet.proto` лежит двумя копиями: `ServiceA/Protos/greet.proto` (клиент) и `ServiceB/Protos/greet.proto` (сервер). При изменении контракта правь обе копии, пересобирай оба образа и перезапускай оба Deployment — иначе новый клиент и старый сервер (или наоборот) не сойдутся по методам/полям.

#### Изменились только манифесты в `k8s/`

```bash
kubectl apply -f k8s/
```

`kubectl apply` сам обновит Deployment и запустит rollout, если изменился pod template (образ, env, порты, probe, resources). Но ConfigMap `filebeat-config` примонтирован через `subPath` и в работающих подах не перечитывается, поэтому после правки `k8s/filebeat-configmap.yaml` обязательно перезапусти поды:

```bash
kubectl apply -f k8s/filebeat-configmap.yaml
kubectl rollout restart deployment/service-a deployment/service-b
```

#### Проверить, какой образ реально в поде

```bash
kubectl get pod -l app=service-a -o jsonpath='{.items[0].status.containerStatuses[0].imageID}'
kubectl get pod -l app=service-a -o jsonpath='{.items[0].status.containerStatuses[0].image}'
```

`imageID` — это sha256 конкретного образа, который сейчас запущен.

#### Откат и версионирование

Посмотреть историю и откатить Deployment:

```bash
kubectl rollout history deployment/service-a
kubectl rollout undo deployment/service-a
```

С осторожностью с тегом `:latest`: `rollout undo` вернёт старый pod template, но тег `service-a:latest` в daemon уже указывает на новый образ, и при `IfNotPresent` под возьмёт именно его. Если нужен надёжный откат, собирай версионные теги:

```powershell
docker build -t service-a:v2 ./ServiceA
```

затем поменяй в `k8s/service-a.yaml` `image: service-a:latest` на `image: service-a:v2` и примени:

```bash
kubectl apply -f k8s/service-a.yaml
kubectl rollout status deployment/service-a --timeout=180s
```

Так у каждой версии свой неизменяемый тег, и `rollout undo` действительно вернёт предыдущий образ.

Если новый под не поднялся, смотри логи упавшего контейнера:

```bash
kubectl logs deployment/service-a -c service-a --previous
kubectl describe pod -l app=service-a
```

## Как это работает

```
ServiceA Pod                                ServiceB Pod
┌─────────────────────────────┐             ┌─────────────────────────────┐
│ service-a :8080             │  gRPC h2c   │ service-b :5000             │
│  GET /call-grpc ────────────┼────────────▶│  Greeter/SayHello           │
│  пишет /app/logs/           │  service-b  │  пишет /app/logs/           │
│    service-a-YYYYMMDD.log   │  :5000      │    service-b-YYYYMMDD.log   │
│                              │             │                              │
│ filebeat (sidecar)          │             │ filebeat (sidecar)          │
│  читает /var/log/app-logs/* │             │  читает /var/log/app-logs/* │
└──────────────┬──────────────┘             └──────────────┬──────────────┘
               │                                           │
               └───────────────┬───────────────────────────┘
                               ▼
      Elasticsearch http://elasticsearch-master.elk.svc.cluster.local:9200
      basic auth elastic / 2QX3gzWqpvF75OtA, индекс filebeat-8.10.0
                               ▼
                 Kibana (Data View filebeat-*)
```

Детали:

- Оба пода используют `emptyDir` `app-logs`. Приложение пишет в `/app/logs`, Filebeat монтирует тот же volume в `/var/log/app-logs` (readOnly).
- Код пишет лог через `Serilog` в два синка: консоль и файл с суточным rolling (`service-a-.log`, `service-b-.log`). Каталог можно переопределить env `LOG_DIR` (по умолчанию `/app/logs`), это удобно для локального запуска `dotnet run`.
- Filebeat 8.10.0 читает `filestream`-инпутом с `id: ${SERVICE_NAME}-logs`, `paths: /var/log/app-logs/*.log`.
- `fields.service: ${SERVICE_NAME}` + `fields_under_root: true` — в документе появляется поле верхнего уровня `service: "service-a"` / `"service-b"`.
- Индекс шаблона `filebeat-*` делает `service` типом `keyword`, поэтому `q=service:service-a` в Elasticsearch — точное совпадение, а не полнотекстовый поиск по токену `service`.
- `output.elasticsearch.allow_older_versions: true` нужен, потому что helm-чарт `elastic/elasticsearch` 8.5.1 поднимает ES 8.5.1, а Filebeat — 8.10.0; без флага Filebeat отказывается подключаться (`Elasticsearch is too old`).
- `setup.template.enabled: false`, `setup.ilm.enabled: false` — Filebeat не пытается ставить свой шаблон/ILM. Индекс создаётся автоматически с именем `filebeat-8.10.0`.
- В шаблоне индекса `number_of_replicas: 0`, потому что кластер однонодовый: с репликой 1 индекс навсегда остаётся `yellow`, а readiness-проба ES-чарта ждёт `green`.

## ELK: как это реально приведено в рабочее состояние

Исходная команда `helm upgrade elasticsearch ... --set xpack.security.http.ssl.enabled=false` не работает по двум причинам:

1. В чарте `elasticsearch-8.5.1` нет значения `xpack.security.http.ssl.enabled` в `values.yaml`. Он игнорируется. Реальное отключение HTTP SSL делается либо через `createCert: false` + свои env, либо (как здесь) патчем env у StatefulSet. При этом transport SSL трогать нельзя: ES 8.5.1 падает с bootstrap check `Transport SSL must be enabled if security is enabled`.
2. Второй `helm upgrade` без `-f`/`--reuse-values` сбросил остальные values, чарт перерендерил `volumeClaimTemplates` с другим storage, и апдейт StatefulSet упал на immutable-поле. Из-за этого релиз стал `failed`, а Secret `elasticsearch-master-credentials` успел перегенерироваться с новым паролем раньше, чем под перезапустился — пароль в Secret перестал совпадать с `ELASTIC_PASSWORD` в работающем поде.

Рабочая последовательность (в текущем кластере уже применена):

### 1. Elasticsearch и Kibana

Если ELK ещё не установлен, порядок такой: сначала поднимаем ES с HTTPS (как в дефолтном чарте), ставим Kibana (её pre-install hook создаёт service-account token, и в kibana-8.5.1 этот скрипт умеет ходить только по HTTPS), и только потом переключаем ES и Kibana на HTTP.

```bash
helm repo add elastic https://helm.elastic.co
helm repo update

# Только для чистой установки: ES с HTTPS, пароль задаём сразу
helm upgrade --install elasticsearch elastic/elasticsearch -n elk --create-namespace \
  --set replicas=1 \
  --set resources.requests.memory=1Gi \
  --set resources.limits.memory=2Gi \
  --set volumeClaimTemplate.resources.requests.storage=5Gi \
  --set secret.password=2QX3gzWqpvF75OtA \
  --wait --timeout 5m

# Только для чистой установки: Kibana по HTTPS, хук создаёт токен
helm upgrade --install kibana elastic/kibana -n elk --wait --timeout 5m
```

Теперь переводим ES на HTTP. `elk/elasticsearch-values.yaml` задаёт `replicas=1`, ресурсы, storage `5Gi`, `protocol: http` (для probe/URL) и пароль `elastic` = `2QX3gzWqpvF75OtA`.

```bash
# Без --wait: под временно поднимется с HTTPS-листенером, а probe уже ходит по http
helm upgrade elasticsearch elastic/elasticsearch -n elk -f elk/elasticsearch-values.yaml
```

Чарт выставляет `xpack.security.http.ssl.enabled=true` (он генерирует сертификаты и включает security + transport TLS). Отключаем **только HTTP TLS** (transport TLS оставляем включённым, иначе ES 8.5.1 не стартует из-за bootstrap check):

```bash
kubectl patch statefulset elasticsearch-master -n elk --type=strategic -p '{"spec":{"template":{"spec":{"containers":[{"name":"elasticsearch","env":[{"name":"xpack.security.http.ssl.enabled","value":"false"}]}]}}}}'

kubectl rollout status statefulset/elasticsearch-master -n elk --timeout=180s
```

Проверка:

```bash
kubectl exec -n elk elasticsearch-master-0 -c elasticsearch -- \
  curl -s -u elastic:2QX3gzWqpvF75OtA http://localhost:9200/_cluster/health?pretty
```

Должно быть `"status" : "green"`.

> Любой следующий `helm upgrade elasticsearch` вернёт `xpack.security.http.ssl.enabled=true`. После него нужно повторить `kubectl patch` и `rollout status`. Всегда обновляйте релиз через `-f elk/elasticsearch-values.yaml` (полный набор values), иначе чарт перерендерит `volumeClaimTemplates` и StatefulSet-апдейт упадёт на immutable-поле.

Переводим Kibana на `http://elasticsearch-master:9200`. Хук pre-upgrade пропускаем (`--no-hooks`), токен уже создан и лежит в secret `kibana-kibana-es-token`:

```bash
helm upgrade kibana elastic/kibana -n elk --no-hooks --wait --timeout 5m -f elk/kibana-values.yaml
```

Если потом понадобится заново создать токен Kibana — верните ES HTTPS или создайте токен вручную через ES API.

Забрать пароль из кластера (если меняли):

```bash
kubectl get secret elasticsearch-master-credentials -n elk -o jsonpath='{.data.password}' | base64 -d
```

В PowerShell:

```powershell
$b64 = kubectl get secret elasticsearch-master-credentials -n elk -o jsonpath='{.data.password}'
[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64))
```

### 3. Шаблон индекса для Filebeat

Создаётся один раз до первого запуска сервисов (в текущем кластере уже создан):

```bash
kubectl port-forward -n elk service/elasticsearch-master 9200:9200
# в другом терминале:
curl -u elastic:2QX3gzWqpvF75OtA -X PUT \
  -H "Content-Type: application/json" \
  --data-binary @elk/es-index-template.json \
  http://127.0.0.1:9200/_index_template/filebeat-custom
```

Если индекс `filebeat-8.10.0` уже успел создаться без шаблона и висит `yellow`:

```bash
curl -u elastic:2QX3gzWqpvF75OtA -X PUT \
  -H "Content-Type: application/json" \
  -d '{"index":{"number_of_replicas":0}}' \
  http://127.0.0.1:9200/filebeat-8.10.0/_settings
```

## Сборка образов

Образы должны попасть в Docker-демон minikube, а не Docker Desktop.

PowerShell:

```powershell
minikube docker-env --shell powershell | Invoke-Expression
docker build -t service-a:latest ./ServiceA
docker build -t service-b:latest ./ServiceB
```

Bash/WSL/Git Bash:

```bash
eval $(minikube docker-env)
docker build -t service-a:latest ./ServiceA
docker build -t service-b:latest ./ServiceB
```

Проверить, что образы видны внутри minikube:

```bash
minikube image ls | grep service-
# или, оставаясь в minikube docker-env:
docker images | grep service-
```

В манифестах стоит `imagePullPolicy: IfNotPresent`, поэтому локальные `:latest` не тянутся из Docker Hub.

## Деплой

```bash
kubectl apply -f k8s/
kubectl rollout status deployment/service-a --timeout=180s
kubectl rollout status deployment/service-b --timeout=180s
kubectl get pods
```

Ожидаемо: два пода в `default`, у каждого `READY 2/2` (app + filebeat).

Важно: `filebeat.yml` примонтирован в контейнер через `subPath`. ConfigMap, смонтированный через `subPath`, не обновляется автоматически. После правки `k8s/filebeat-configmap.yaml`:

```bash
kubectl apply -f k8s/filebeat-configmap.yaml
kubectl rollout restart deployment/service-a deployment/service-b
```

## Проверка

### 1. HTTP → gRPC

```bash
kubectl port-forward service/service-a 8081:80
# в другом терминале:
curl http://localhost:8081/call-grpc
```

Ответ:

```json
{"grpcResponse":"Hello from Service B, Service A!"}
```

Также есть `GET /health` → `{"status":"ok"}` (используется readiness-пробой).

### 2. Документы в Elasticsearch

```bash
kubectl port-forward -n elk service/elasticsearch-master 9200:9200
# в другом терминале:
curl -u elastic:2QX3gzWqpvF75OtA "http://localhost:9200/_cat/indices?v"
curl -u elastic:2QX3gzWqpvF75OtA "http://localhost:9200/_search?pretty&q=service:service-a"
curl -u elastic:2QX3gzWqpvF75OtA "http://localhost:9200/_search?pretty&q=service:service-b"
```

Если `localhost` на Windows резолвится в IPv6 и port-forward не отвечает — используйте `http://127.0.0.1:9200`.

В документах должны быть:

- `service: "service-a"` / `"service-b"`
- `message` с текстом лога
- `log.file.path: /var/log/app-logs/service-a-YYYYMMDD.log` (или `service-b-...`)
- `host.name` = имя пода

### 3. Kibana

```bash
kubectl port-forward -n elk service/kibana-kibana 5601:5601
```

Открыть `http://localhost:5601`, логин `elastic` / `2QX3gzWqpvF75OtA`.

Создать Data View:

- Stack Management → Data Views (Index Patterns) → Create data view
- Name: `filebeat-*`
- Index pattern: `filebeat-*`
- Timestamp field: `@timestamp`

В Discover фильтр KQL: `service : "service-a"` или `service : "service-b"`, либо обычный поиск по тексту `Hello from Service B`.

## Что именно настроено в сервисах

**Service B**

- `appsettings.json`:
  ```json
  "Kestrel": {
    "Endpoints": {
      "Grpc": { "Url": "http://0.0.0.0:5000", "Protocols": "Http2" }
    }
  }
  ```
  Без TLS gRPC требует HTTP/2, поэтому `Protocols: Http2` обязателен.
- В `Program.cs` нет `UseHttpsRedirection`.
- `GreeterService.SayHello` пишет в лог `The message is received from {Name}` и возвращает `Hello from Service B, {Name}!`.
- Serilog пишет в `/app/logs/service-b-.log`, ротация по дням (`service-b-YYYYMMDD.log`).

**Service A**

- Пакеты: `Grpc.Net.Client`, `Grpc.Net.ClientFactory` (именно он даёт `AddGrpcClient<T>`), `Google.Protobuf`, `Grpc.Tools`.
- `AddGrpcClient<Greeter.GreeterClient>` с адресом из `SERVICE_B_URL`, default `http://service-b:5000`.
- `GET /call-grpc` вызывает `SayHelloAsync(new HelloRequest { Name = "Service A" })`.
- Serilog пишет в `/app/logs/service-a-.log`.
- Kestrel слушает `:8080`, Service `service-a` публикует порт `80` → `targetPort: 8080`.

## Отладка

Основные команды:

```bash
# состояние подов и причины рестартов
kubectl get pods -o wide
kubectl describe pod <pod-name>
kubectl get events --sort-by=.lastTimestamp

# логи контейнеров
kubectl logs deployment/service-a -c service-a
kubectl logs deployment/service-a -c filebeat
kubectl logs deployment/service-b -c service-b
kubectl logs deployment/service-b -c filebeat
kubectl logs deployment/service-a -c service-a --previous

# что реально лежит в общем volume
kubectl exec deployment/service-a -c service-a -- ls -l /app/logs
kubectl exec deployment/service-a -c service-a -- tail -n 20 /app/logs/service-a-*.log
kubectl exec deployment/service-a -c filebeat -- ls -l /var/log/app-logs

# конфиг, который видит Filebeat
kubectl exec deployment/service-a -c filebeat -- cat /usr/share/filebeat/filebeat.yml

# проверить HTTP сервиса изнутри кластера
kubectl run tmp-curl --rm -it --restart=Never --image=curlimages/curl -- \
  curl -s http://service-a/call-grpc

# проверить Elasticsearch
kubectl exec -n elk elasticsearch-master-0 -c elasticsearch -- \
  curl -s -u elastic:2QX3gzWqpvF75OtA http://localhost:9200/_cat/indices?v
```

Типовые симптомы:

| Симптом | Причина / что делать |
|---|---|
| `Filebeat: Elasticsearch is too old ... ES=8.5.1, Beat=8.10.0` | Добавить `output.elasticsearch.allow_older_versions: true` (уже в конфиге), перезапустить поды. |
| `Filebeat: 401 Unauthorized` | Пароль в `filebeat-configmap.yaml` не совпадает с Secret. Сверить `kubectl get secret elasticsearch-master-credentials -n elk -o jsonpath='{.data.password}' \| base64 -d`. |
| `Filebeat: connection refused` / поток логов висит | ES недоступен или не Ready. Смотреть `kubectl get pods -n elk`, `kubectl logs -n elk elasticsearch-master-0 -c elasticsearch`. |
| ES под `0/1`, в логах readiness `Cluster is not yet ready` | Кластер `yellow` из-за реплик индекса. Выставить `number_of_replicas: 0` (шаблон и существующий индекс). |
| Index `yellow` | То же: однонодный ES, реплика не может разместиться. `PUT /filebeat-8.10.0/_settings` с `number_of_replicas: 0`. |
| Изменения в ConfigMap не применяются | ConfigMap смонтирован через `subPath`. Нужен `kubectl rollout restart deployment/...`. |
| `rpc error: ... HTTP/2` / gRPC падает | Service B слушает не HTTP/2 или включён HTTPS redirect. Проверить `Protocols: Http2`, отсутствие `UseHttpsRedirection`, `SERVICE_B_URL` в Service A. |
| Pod в `ImagePullBackOff` / старый код в поде | Образ собран не в minikube daemon. Пересобрать после `minikube docker-env`, затем `kubectl rollout restart deployment/service-a` (или `service-b`). |
| `helm upgrade elasticsearch` упал: `updates to statefulset spec ... are forbidden` | Не передали полный values-файл, чарт поменял `volumeClaimTemplates`. Использовать `-f elk/elasticsearch-values.yaml` со storage `5Gi`. |
| Kibana pre-upgrade hook падает: `Protocol "http:" not supported` | Хук kibana-8.5.1 умеет только https. Обновлять Kibana с `--no-hooks` (токен уже создан первым install). |
| На Windows не работает `eval $(minikube docker-env)` | В PowerShell: `minikube docker-env --shell powershell \| Invoke-Expression`; или Git Bash/WSL. |
| `port-forward` не отвечает на `localhost` | Порт может слушаться на `127.0.0.1`; использовать `http://127.0.0.1:<port>`. |

Пересборка и обновление после изменения кода:

```powershell
minikube docker-env --shell powershell | Invoke-Expression
docker build -t service-a:latest ./ServiceA
kubectl rollout restart deployment/service-a
```

Удалить всё, что создано этой задачей (ELK не трогается):

```bash
kubectl delete -f k8s/
```
