# Kubernetes Deep-Dive Roadmap

- собрать два микросервиса в кубере с http и grpc взаимодействием и sidecar для логов в ELK
- гитопс - поднять гит, арго. собрать кластер k8s, гит -> арго -> k8s

## Что разобрать дальше (после k8s-sample)

Первый пункт выше фактически закрыт в `lessons/k8s-sample` (Service A → gRPC Service B, Filebeat sidecar → Elasticsearch/Kibana, Helm для ELK). Ниже — что осталось не затронуто на практике и в каком порядке это добирать.

### Уже отработано

- Minikube, Pod / Deployment / Service, `kubectl` (get/describe/logs/exec/port-forward/events)
- ConfigMap (env, envFrom, volumes, projected), Secret (env, volume), Namespace
- liveness/readiness probes, requests/limits, QoS и eviction (теория)
- Ingress без TLS (nginx), DNS внутри кластера
- PV/PVC вручную, `emptyDir`, `hostPath`
- Helm: install/upgrade/rollback, values; разобраны реальные грабли (ES StatefulSet, immutable `volumeClaimTemplates`, TLS, Kibana hook)
- sidecar-паттерн (Filebeat), логирование в ELK, HTTP → gRPC
- базовый pod security (`runAsNonRoot`, PSS-команды в `start.md`), RBAC-команды в `start.md`

### Пробелы по приоритету

| Тема | Что в папке сейчас | Что подучить |
|---|---|---|
| **Многонодовый кластер и планирование** | Только однонодовый minikube | kind с 3 нодами / `minikube start --nodes=3`: `nodeSelector`, affinity/anti-affinity, taints/tolerations, topologySpreadConstraints, priority/preemption, `cordon`/`drain` |
| **Stateful-нагрузки** | StatefulSet только «чужой» (ES из Helm) | Свой StatefulSet + headless Service + `volumeClaimTemplates`; PVC переживает удаление пода; ordered rollout |
| **Storage глубже** | PV/PVC с `hostPath`, `emptyDir`; StorageClass не писали | StorageClass, dynamic provisioning, `WaitForFirstConsumer`, `allowVolumeExpansion`, reclaim policy, access modes, CSI (provision/attach/mount), БД в K8s через оператор |
| **Остальные контроллеры** | Есть один Job в yaml, нет CronJob/DaemonSet | CronJob (бэкап), Job с `completions`/`parallelism`/`backoffLimit`, DaemonSet (агент на каждой ноде), стратегии Deployment (`Recreate`, параметры rolling), initContainers |
| **NetworkPolicy** | Ни одного манифеста, только упоминание в теории | Default-deny + точечные разрешения; проверить, как ломается трафик Service A → B; ограничения CNI |
| **CNI / kube-proxy / DNS глубже** | Теория в README, k8s-sample использует готовое | Calico/Cilium на kind, сравнить iptables/IPVS/eBPF, headless Service, EndpointSlice, `ExternalName`, диагностика через `netshoot` |
| **Ingress TLS и Gateway API** | Ingress без TLS, остальное через port-forward | cert-manager + TLS, несколько хостов/путей, Gateway API как преемник Ingress |
| **Безопасность** | `runAsNonRoot`, PSS-команды в `start.md`; Vault/Consul только в docker-compose | RBAC манифестами, ServiceAccount + automount token, шифрование etcd, External Secrets Operator + Vault (Kubernetes auth), Kyverno/OPA, `readOnlyRootFilesystem`, `capabilities.drop`, seccomp, supply chain (trivy/cosign/SBOM) |
| **Observability (кроме логов)** | ELK/Filebeat есть | metrics-server, `kubectl top`, kube-prometheus-stack, kube-state-metrics/cAdvisor, алерты, SLO, OpenTelemetry + Tempo/Jaeger, аудит-логи |
| **HPA / VPA / PDB / Quota** | Нет | HPA по CPU и custom-метрике, VPA, PDB при drain, ResourceQuota/LimitRange на namespace |
| **Probes и жизненный цикл** | liveness/readiness, без startup и graceful shutdown | startupProbe, preStop, `terminationGracePeriodSeconds`, SIGTERM, initContainers, `kubectl debug` для distroless |
| **GitOps и доставка** | Цель в шапке этого файла, артефактов нет | Argo CD/Flux, auto-sync/self-heal, app-of-apps, Kustomize overlays, собственный Helm-чарт, Argo Rollouts canary/blue-green, доставка по digest |
| **Control plane и day-2** | Теория в `kubernetes_intro_course` | kubeadm/kind, etcd snapshot/restore, upgrade кластера, CRI/`crictl`, kubelet, статические поды, сертификаты |
| **Расширяемость** | Нет | CRD + controller-runtime, свой оператор, mutating/validating webhook, finalizers |
| **Service Mesh** | Только обзор Consul Connect | Istio/Linkerd или Consul Connect: mTLS, traffic shifting, retries; когда mesh оправдан |
| **Multi-tenancy / платформа** | Нет | ResourceQuota + NetworkPolicy + PSS на namespace, vCluster/Capsule, multi-cluster, Backstage/IDP |

### Порядок практики

1. **Многонодовый kind-кластер + планирование**: affinity/taints/tolerations, PDB, drain, HPA + metrics-server, ResourceQuota.
2. **StatefulSet + StorageClass + CronJob + DaemonSet**: свой StatefulSet с PVC, бэкап по CronJob, агент DaemonSet.
3. **Сеть и безопасность**: NetworkPolicy default-deny для `k8s-sample` (разрешить только `service-a → service-b` и Filebeat → ES), Ingress TLS/cert-manager, RBAC/ServiceAccount, Kyverno-политика против `:latest`.
4. **Наблюдаемость**: kube-prometheus-stack, алерты на `OOMKilled`/`PodNotReady`, OTel-трейсы для цепочки Service A → Service B.
5. **GitOps**: собственный Helm-чарт или Kustomize для `k8s-sample` → Argo CD → Argo Rollouts canary.
6. **Только потом** control plane (kubeadm, etcd restore, upgrade), CRD/операторы и service mesh.

## UI для кластера
- **Lens**, **Headlamp**, **Kite** — десктоп/лёгкий веб
- **Rancher**, **Kubesphere**, **Devtron** — платформы
- Облако: GKE/EKS/AKS консоли

---

## Три ключевые концепции Helm

Chart - пакет, содержащий все шаблоны манифестов и файлы конфигурации для приложения
Release - конкретный экземпляр чарта, развернутый в кластере. Один чарт можно установить много раз под разными именами
Repository - хранилище, где публикуются и откуда можно скачать чарты

## Как устроен Helm-чарт

Чарт — это директория со строгой структурой. Вот ключевые файлы:

```text
my-chart/
├── Chart.yaml          # Метаданные: имя, версия, описание чарта
├── values.yaml         # Значения по умолчанию для шаблонов
└── templates/          # Директория с шаблонами Kubernetes-манифестов
    ├── deployment.yaml
    ├── service.yaml
    └── _helpers.tpl    # Вспомогательные шаблоны (например, для имен)
```

Главная магия происходит в templates/ и values.yaml. Шаблоны написаны на языке Go templates и используют специальные выражения для подстановки значений. Например, в шаблоне Deployment может быть строка:

```yaml
image: {{ .Values.image.repository }}:{{ .Values.image.tag }}
```

А в values.yaml вы задаёте значения по умолчанию:

```yaml
image:
  repository: nginx
  tag: "1.25-alpine"
```

При установке Helm «рендерит» шаблоны, подставляя значения из values.yaml, и получает готовые YAML-манифесты, которые отправляет в API-сервер Kubernetes.

## Как используют Helm: основной рабочий процесс

Вся работа с Helm строится вокруг трёх команд, которые покрывают жизненный цикл приложения:

1. Установка (helm install)

    Разворачивает чарт в кластере, создавая новый релиз.

    ```bash
    # Установить чарт из репозитория
    helm install my-nginx bitnami/nginx --namespace web

    # Или установить локальный чарт с переопределением значений
    helm install my-app ./my-chart -f values-prod.yaml
    ```

2. Обновление (helm upgrade)

    Обновляет существующий релиз. Это может быть как смена версии чарта, так и изменение параметров (например, числа реплик) без обновления самого чарта.

    ```bash
    # Обновить релиз, изменив количество реплик "на лету"
    helm upgrade my-nginx bitnami/nginx --set replicaCount=5

    # Или применить новый файл значений
    helm upgrade my-app ./my-chart -f values-prod-v2.yaml
    ```

3. Откат (helm rollback)

    Возвращает релиз к предыдущей ревизии. Это ключевое преимущество Helm: он отслеживает каждое изменение как пронумерованную ревизию, и откат затрагивает все ресурсы приложения (Deployment, Service, ConfigMap и т.д.), а не только один тип.

    ```bash
    # Откатить релиз "my-app" к ревизии номер 2
    helm rollback my-app 2
    ```

## 0. Предварительные требования (закрыть до старта)

Docker-база снимает нижний слой, но в K8s есть два места, где пробелы из Docker-теста станут ежедневной болью. Закройте их **до** погружения в control plane.

| Тема | Что нужно понять | Зачем в K8s |
|---|---|---|
| **CNI и IP-per-Pod** | Как Pod получает IP, чем overlay (VXLAN) отличается от routed/L2, что такое veth, bridge, iptables/IPVS | В Docker вы знали bridge/host/overlay/macvlan — здесь это **CNI-плагины** (Calico, Cilium, Flannel) |
| **DNS в кластере** | CoreDNS, резолвинг `<svc>.<ns>.svc.cluster.local`, headless-сервисы, `ndots` | В Docker был embedded DNS `127.0.0.11` — здесь CoreDNS + kube-dns Service |
| **Linux networking** | iptables conntrack, IPVS, eBPF (обзорно) | kube-proxy, NetworkPolicy, Cilium |



**Практика:** поднимите kind-кластер, запустите два Pod’а, посмотрите `ip route`, `iptables-save`, `nslookup` изнутри Pod’а. Это лучший способ «пощупать» CNI и DNS.

---

## 1. Control Plane Deep Dive

**Цель:** понимать каждый компонент и путь запроса от `kubectl apply` до Running-контейнера.

| Компонент | Что копать |
|---|---|
| **kube-apiserver** | Цепочка AuthN → AuthZ → Mutating Admission → Schema/CEL validation → Validating Admission → Conversion → Storage → Watch fan-out |
| **etcd** | Raft, MVCC, watch, lease, compaction, backup/restore, defrag, квоты |
| **kube-scheduler** | Framework plugins, predicates/priorities, preemption, topology spread, custom schedulers |
| **kube-controller-manager** | Reconcile loop, informer/workqueue, Deployment/ReplicaSet/GC/Node controllers |
| **kubelet** | PLEG state machine, CRI, probes, graceful shutdown, eviction |
| **CRI** | containerd vs CRI-O, snapshotter, `crictl` |
| **Cloud-controller-manager** | LB, route, node, volume — как облако интегрируется |

**Ключевая ментальная модель:** Kubernetes — это распределённая машина состояний вокруг etcd-лога, где каждый компонент — контроллер, который watch’ит объекты и reconcile’ит реальное состояние к декларированному.

**Ресурсы:**

- **Kubernetes the Hard Way** (Kelsey Hightower) — обязательный практикум: собрать control plane и worker’ы вручную, без скриптов.
- «Kubernetes Production Mastery» curriculum — production-фокус для senior platform engineers.
- Статьи из deep-dive серии: «Почему всё через API Server», «Как Pod рождается и умирает».

**Практика (lab):**
1. Поднимите кластер через `kubeadm` на 3 VM (1 CP + 2 worker).
2. Сломайте etcd (остановите) — посмотрите, что происходит с API и с уже запущенными Pod’ами.
3. Сделайте `etcdctl snapshot save` и restore.
4. Напишите простой controller на client-go, который watch’ит ConfigMap и пишет лог.

**Критерий готовности:** можете нарисовать полный путь `kubectl apply` → apiserver → etcd → scheduler → kubelet → CRI → running container, с указанием, где что может сломаться.

---

## 2. Networking (CNI, Service, Ingress, NetworkPolicy)

**Цель:** диагностировать «Pod не видит Service», «Ingress 502», «NetworkPolicy не пускает», понимать data plane.

| Слой | Темы |
|---|---|
| **Pod-to-Pod** | CNI-плагины: Calico (BGP, iptables), Cilium (eBPF), Flannel (VXLAN), routed vs overlay |
| **Service** | ClusterIP, NodePort, LoadBalancer, ExternalName; kube-proxy iptables vs IPVS; headless |
| **Ingress / Gateway API** | Ingress-контроллеры (nginx, Traefik), Gateway API как successor |
| **DNS** | CoreDNS, stub domains, `ndots`, headless-резолвинг |
| **NetworkPolicy** | Default-deny, egress/ingress, namespaceSelector, ipBlock; ограничения CNI |
| **Service Mesh** | Istio/Linkerd: mTLS, traffic shifting, observability — когда нужен, когда overkill |

**Ресурсы:**
- [Kubernetes Deep Dive — Networking](https://iq-universe.github.io/iq-blog/series/kubernetes-deep-dive/).
- Cilium docs (eBPF dataplane) — для platform-уровня.
- «Kubernetes Networking» (книга / курс) — если нужен структурированный текст.

**Практика (lab):**
1. Разверните Calico и Cilium по очереди на kind; сравните `iptables-save` и eBPF-карты.
2. Напишите NetworkPolicy default-deny + разрешите только конкретный namespace.
3. Сломайте CoreDNS — посмотрите, как ведёт себя резолвинг и как это диагностировать (`kubectl run debug --image=nicolaka/netshoot`).
4. Настройте Ingress с TLS и Gateway API — сравните.

**Критерий готовности:** по симптому («A не пингует B по имени») выдаёте упорядоченный чеклист из 8+ шагов, включая DNS, NetworkPolicy, CNI, kube-proxy, Service endpoints.

---

## 3. Storage (CSI, PV/PVC, StatefulSet)

**Цель:** понимать жизненный цикл тома, выбирать StorageClass, запускать stateful-нагрузки осознанно.

| Тема | Что копать |
|---|---|
| **CSI** | Три фазы: provisioning, attach, mount; controller vs node plugins |
| **PV/PVC** | Binding, reclaim policy, access modes (RWO/ROX/RWX/RWOP) |
| **StorageClass** | Dynamic provisioning, volumeBindingMode (WaitForFirstConsumer), allowVolumeExpansion |
| **StatefulSet** | Stable network ID, ordered rollout, PVC templates |
| **emptyDir / hostPath** | Когда можно, когда антипаттерн |
| **БД в K8s** | Операторы (CloudNativePG, Vitess), когда managed-БД лучше |

**Ресурсы:**
- Deep-dive серия, часть 4: «Почему storage такой сложный» — от emptyDir до CSI three-phase mount.
- CSI spec (обзорно) + docs вашего облачного CSI (EBS, Azure Disk, GCE PD).

**Практика (lab):**
1. Разверните StatefulSet с PVC template (3 реплики), убейте Pod — проверьте, что PVC переиспользуется.
2. Создайте StorageClass с `WaitForFirstConsumer` и без — сравните поведение scheduling.
3. Разверните оператор CloudNativePG (или PostgreSQL operator) и сделайте failover.

**Критерий готовности:** можете объяснить, почему Pod в `Pending` из-за PVC, и как это исправить на уровне StorageClass / node affinity.

---

## 4. Workloads, Scheduling & Resource Management

**Цель:** управлять размещением, ресурсами и жизненным циклом нагрузок в production.

| Тема | Что копать |
|---|---|
| **Requests vs Limits** | Главная путаница новичков: requests → scheduling, limits → throttling/OOM |
| **QoS** | Guaranteed / Burstable / BestEffort — как влияет на eviction |
| **Scheduling** | Affinity/anti-affinity, taints/tolerations, topology spread, priority/preemption |
| **Autoscaling** | HPA (metrics), VPA, Cluster Autoscaler / Karpenter |
| **PDB** | PodDisruptionBudget — защита при drain/upgrade |
| **Probes** | Startup / readiness / liveness — правильные таймауты и что они **не** лечат |
| **Graceful shutdown** | `terminationGracePeriodSeconds`, preStop, SIGTERM — прямой перенос Docker-знания |

**Ресурсы:**
- Deep-dive часть 5: «Как K8s делит и защищает ресурсы» — cgroups → QoS → HPA/VPA/CA.
- Karpenter docs (если облако) — современный autoscaling.

**Практика (lab):**
1. Создайте Deployment с `requests` без `limits` и с `limits` — сравните поведение при нагрузке и OOM.
2. Настройте HPA на custom metric (например, RPS через Prometheus Adapter).
3. Сделайте drain ноды с PDB и без — посмотрите разницу.
4. Смоделируйте «Pod OOMKilled» и «Pod Pending из-за requests» — напишите runbook.

**Критерий готовности:** можете по `kubectl describe pod` определить, почему Pod не запускается (resources, affinity, taints, PVC), и предложить фикс.

---

## 5. Security & Multi-tenancy

**Цель:** строить платформу с least privilege, изоляцией и supply-chain безопасностью.

| Тема | Что копать |
|---|---|
| **AuthN/AuthZ** | ServiceAccount, RBAC (Role/ClusterRole/Binding), OIDC, impersonation |
| **Admission** | Validating/Mutating webhooks, CEL `ValidatingAdmissionPolicy`, Kyverno/OPA Gatekeeper |
| **Pod Security** | Pod Security Standards (restricted/baseline), `securityContext`: runAsNonRoot, readOnlyRootFilesystem, capabilities drop, seccomp |
| **Secrets** | External Secrets Operator, Vault, sealed-secrets — почему native Secret не «секрет» |
| **Supply chain** | cosign verify, SBOM (syft), trivy, Kyverno policy на digest/signature |
| **Multi-tenancy** | Namespace isolation, NetworkPolicy, ResourceQuota, LimitRange, vCluster / Capsule / HNC |

**Ресурсы:**
- CKS (Certified Kubernetes Security Specialist) curriculum — обязательный ориентир.
- Deep-dive часть 7: «Как K8s управляет собой» — Operator, Admission Webhook, Service Mesh.
- «Kubernetes & OpenShift Best Practices Guide 2026» — Part 5 (RBAC, Pod Security Admission).

**Практика (lab):**
1. Настройте RBAC: разработчик может только `get/list` Pod’ов в своём namespace.
2. Напишите Kyverno-политику, запрещающую `:latest` и require `runAsNonRoot`.
3. Разверните External Secrets Operator + Vault (dev) — секрет не в Git.
4. Проверьте образ через cosign verify + trivy; настройте admission, который блокирует unsigned образы.

**Критерий готовности:** можете провести аудит кластера на PSS restricted и объяснить каждый пункт, который не проходит.

---

## 6. Observability & Day-2 Operations

**Цель:** видеть кластер и приложения, диагностировать деградацию и инциденты.

| Тема | Что копать |
|---|---|
| **Metrics** | Prometheus, kube-state-metrics, cAdvisor, node-exporter; recording rules, alerting |
| **Logs** | Loki / ELK; kubelet log rotation; structured logging |
| **Traces** | OpenTelemetry Collector, Tempo/Jaeger; инструментирование приложений |
| **Events & audit** | `kubectl events`, audit policy, `docker events` → k8s events |
| **Day-2** | Upgrade strategy (control plane, nodes), etcd backup/DR, node lifecycle, capacity |
| **Cost** | Kubecost / OpenCost, requests overprovisioning, right-sizing |

**Ресурсы:**
- «Kubernetes Production Mastery» — observability stack, alerting, cost optimization.
- OpenTelemetry docs — vendor-neutral instrumentation.

**Практика (lab):**
1. Разверните kube-prometheus-stack; настройте алерт на `OOMKilled` и `PodNotReady`.
2. Соберите OTel Collector + Tempo, отправьте трейсы из тестового приложения.
3. Сделайте etcd backup и restore на отдельном кластере — измерьте RTO.
4. Проведите upgrade кластера с 1.29 → 1.30 (kubeadm) с PDB и без — сравните downtime.

**Критерий готовности:** по инциденту («латентность выросла») строите цепочку: Service → Pod → node → CNI → storage → app metrics, и знаете, какой инструмент на каждом шаге.

---

## 7. Extensibility: CRD, Controllers, Operators

**Цель:** расширять Kubernetes под нужды платформы, а не только потреблять API.

| Тема | Что копать |
|---|---|
| **CRD** | Схема, versioning, conversion webhooks, structural schema |
| **Controller-runtime** | Informer, workqueue, reconcile loop, finalizers |
| **Operator pattern** | Stateful-приложения, day-2 автоматизация |
| **Admission webhooks** | Mutating/Validating, sidecar injection, policy |
| **Aggregation layer** | Custom API servers (редко, но для platform — полезно знать) |

**Ресурсы:**
- «Programming Kubernetes» (Kubernetes API, controller-runtime) — книга.
- Kubebuilder / Operator SDK tutorials.
- Deep-dive часть 7 (Operator, webhook).

**Практика (lab):**
1. Напишите CRD `PlatformApp` и контроллер, который создаёт Deployment + Service + Ingress.
2. Добавьте finalizer, который чистит внешний ресурс (например, DNS-запись) при удалении.
3. Напишите mutating webhook, который инжектит sidecar с OTel.

**Критерий готовности:** можете объяснить разницу между reconciliation и императивным скриптом, и почему operator устойчив к рестартам.

---

## 8. GitOps & Delivery

**Цель:** декларативная, аудируемая и обратимая доставка.

| Тема | Что копать |
|---|---|
| **GitOps** | Argo CD / Flux: sync, drift detection, app-of-apps, multi-cluster |
| **Helm / Kustomize** | Chart design, values, overlays; когда что |
| **Progressive delivery** | Canary/blue-green (Argo Rollouts, Flagger) |
| **Image policy** | digest, cosign verify в admission, автоматический bump |
| **CI для образов** | Kaniko/Buildah/buildx, registry cache, affected-only builds |

**Ресурсы:**
- DevOps/SRE roadmap 2026: GitOps (Argo CD/Flux) — default Kubernetes delivery model.
- Argo CD docs + «Kubernetes Production Mastery» GitOps module.

**Практика (lab):**
1. Разверните Argo CD, подключите Git-репозиторий, настройте auto-sync + self-heal.
2. Сделайте app-of-apps для 5 сервисов.
3. Настройте Argo Rollouts canary с анализом Prometheus-метрик.

**Критерий готовности:** любой деплой воспроизводим из Git, откат — через `git revert`, и вы можете объяснить, что произойдёт при drift.

---

## 9. Multi-cluster, Scale & Platform Engineering

**Цель:** мыслить категориями платформы, а не одного кластера.

| Тема | Что копать |
|---|---|
| **Multi-cluster** | Cluster API, Karmada, fleet management; когда нужен второй кластер |
| **Scale** | 5000-node clusters, apiserver latency, etcd sizing, watch optimization |
| **Platform Engineering** | Internal Developer Platform, Backstage, golden paths, self-service |
| **SLO** | SLI/SLO/error budget для платформы (не только приложений) |

**Ресурсы:**
- Staff-level roadmap от harut8: multi-cluster control planes, GitOps engines, supply-chain security, performance tuning 5000-node clusters.
- DevOps/SRE roadmap 2026: Platform Engineering + Backstage как доминирующая senior-траектория.

**Практика (capstone):**
Постройте **мини-платформу**:  
- 2 кластера (kind + managed),  
- Argo CD fleet,  
- Golden path: разработчик делает PR с `PlatformApp` CR → платформа создаёт namespace, quota, NetworkPolicy, Deployment, Service, Ingress, мониторинг, алерты.  
- Admission-политики (Kyverno) на PSS restricted + signed images.  
- Документация и runbook’и.

---

## 10. Сертификации (ориентир, не самоцель)

| Сертификация | Когда | Зачем |
|---|---|---|
| **CKA** | После этапов 1–4 | Подтверждает операционный фундамент; полезно, но для platform — недостаточно |
| **CKS** | После этапа 5 | Security-фокус; для платформенной команды — практически обязательный ориентир |
| **KCNA / KCSA** | Опционально | Обзорные; не заменяют глубину |

Рынок: CKA + CKS — стандартный набор для platform/senior; salary band senior platform engineer ~$160–220k. Не собирайте сертификаты ради сертификатов — стройте портфолио работающих систем.

---

## 11. Ресурсы (сводка)

**Книги:**
- «Kubernetes Patterns» (Ibryam, Huß) — паттерны для платформы.
- «Programming Kubernetes» (Hausenblas, Schimanski) — controllers/CRD.
- «Production Kubernetes» (Rosset et al.) — production-практики.

**Практикумы:**
- **Kubernetes the Hard Way** — обязательный.
- **Kubernetes Production Mastery** (curriculum) — senior platform/SRE.
- **Exploring Kubernetes** — прогрессивный путь от app dev до platform engineer.

**Серии статей:**
- Kubernetes Deep Dive (7 частей: API, Pod lifecycle, networking, storage, resources, deployment, operators).
- Staff-level roadmap (Linux primitives → multi-cluster federation).

**Справочники:**
- DevOps/SRE Roadmap 2026 — зависимостная цепочка навыков.
- CKS curriculum — для security-этапа.

---

## 12. Примерный таймлайн (при 10–15 ч/нед)

| Месяц | Фокус | Артефакт |
|---|---|---|
| 0 | Предварительные: CNI, DNS, Linux networking | kind + tcpdump/netshoot отчёт |
| 1 | Control plane + etcd + kubeadm | Hard Way кластер + etcd restore |
| 2 | Networking + Storage | NetworkPolicy lab + StatefulSet + CSI |
| 3 | Workloads, scheduling, resources | HPA/VPA/PDB lab + OOM runbook |
| 4 | Security & multi-tenancy | Kyverno policies + RBAC audit + cosign |
| 5 | Observability & Day-2 | Prometheus/OTel + upgrade + etcd DR |
| 6 | Extensibility | Свой operator на kubebuilder |
| 7 | GitOps & delivery | Argo CD app-of-apps + Rollouts |
| 8 | Multi-cluster + capstone | Мини-платформа с golden path |

---

## 13. Чеклист «senior platform engineer по K8s»

- [ ] Могу нарисовать путь запроса от `kubectl apply` до running container и назвать точки отказа.
- [ ] Объясняю разницу requests/limits и последствия для QoS/eviction.
- [ ] Диагностирую Pod в `Pending`/`CrashLoopBackOff`/`OOMKilled` по `describe`/`events`/`logs`.
- [ ] Настраиваю CNI (Calico/Cilium) и объясняю data plane.
- [ ] Пишу NetworkPolicy default-deny и проверяю её.
- [ ] Разворачиваю StatefulSet с CSI и делаю failover.
- [ ] Провожу аудит на PSS restricted и чиню несоответствия.
- [ ] Настраиваю admission-политики (Kyverno/OPA) на signed images.
- [ ] Делаю etcd backup/restore и upgrade кластера с PDB.
- [ ] Пишу собственный controller/operator на controller-runtime.
- [ ] Строю GitOps-пайплайн с Argo CD и canary.
- [ ] Могу спроектировать multi-tenant платформу с golden path.

---

> **Главный принцип:** не учите K8s через `kubectl run` и императивные команды. Сразу — манифесты, Helm/Kustomize, GitOps. Docker-фундамент даёт вам понимание нижнего слоя; задача этого роадмапа — надстроить control plane, сеть, storage, security и платформенную инженерию так, чтобы вы могли **объяснять, а не запоминать**.