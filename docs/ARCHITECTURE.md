# 🏗️ Архитектура PortSentinel

## Control Center (0.7.0)

`Program` собирает существующие сервисы и рабочие процессы, а `ControlCatalog` предоставляет прямые типизированные маршруты.
`ControlCenterApp` владеет состоянием выбранного раздела/действия и поиска; версии больше не являются обязательной структурой навигации.
`ControlOverviewService` читает сеть, инвентарь ETW, Firewall и две истории независимо, не выполняя системных мутаций.
`WorkspaceSelection`, `WorkspaceText`, `WorkspaceFrame`, `WorkspaceDisplay` и `WorkspaceDialog` — переиспользуемые компоненты;
`NetworkWorkspace` использует их для таблицы, фильтра, сортировки и подробностей. Чистые функции компоновки тестируются без консоли.
Прежние экраны остаются рабочими процессами; `--legacy-menu` сохраняет старый вход. Сервисные и SQLite-схемы прежние.

## Firewall Center (0.6.1)

`FirewallCenter` → `ManagedFirewallService` → `IFirewallBackend` / `WindowsFirewallBackend` (COM API).

- `FirewallCorrelationService` — чистое сопоставление наблюдаемого соединения и кандидатов.
- `FirewallJournal` — отдельные JSON-записи намерения, резервируемые атомарной заменой и межпроцессной блокировкой.
- `Diagnose` связывает полный снимок и записи журнала под межпроцессной блокировкой; `ReconcilePending` обновляет только метаданные.
- Структурная валидация, SHA-256 ревизии записи для защиты от устаревшего плана отката (не цифровая подпись).
- Проверки выполняются на уровне сервиса и непосредственно перед Add/Remove в адаптере.
- У UI есть только создание своего правила и его откат, без операции изменения сторонних правил.
- Фоновая проверка срока работает с подтверждённой политикой временных правил. SQLite-схема не меняется.

Подробнее: [FIREWALL.md](FIREWALL.md).

## ETW (0.5.9)

PortSentinel 0.5.9 стабилизирует ETW Session Guard поверх существующего read-only capture pipeline. Новый слой выполняет preflight inventory, сохраняет диагностику backend/fallback и предоставляет отдельный owned-only cleanup для orphan sessions.

```mermaid
flowchart LR
    UI[PortSentinelV58App / TUI] --> GUARDED[GuardedEtwCaptureService]
    UI --> SESSION[EtwSessionGuardService]
    GUARDED --> INVENTORY[Active Session Inventory]
    GUARDED --> ETW[EtwTelemetryService]
    ETW --> KERNEL[TraceEvent Kernel NetworkTCPIP]
    ETW --> FALLBACK[Windows IP Helper Snapshot]
    GUARDED --> DIAG[Attempt / Fallback Diagnostics]
    UI --> ARCHIVE[TelemetryArchiveService]
    ARCHIVE --> DB[(SQLite telemetry_captures / telemetry_events)]
    SESSION --> REPORTS[JSON / Markdown]
    SESSION --> OWNED[PortSentinel-* Cleanup]
    UI --> V57[PortSentinelV57App / Installer Watch]
```

## Session inventory

`EtwSessionGuardService.Inspect` вызывает `TraceEventSession.GetActiveSessionNames()` и получает только имена активных ETW logger sessions.

Результат содержит:

- timestamp inventory;
- success/error status;
- полный список session names;
- subset имён, подтверждённых реестром;
- owned/foreign counters.

Inventory не attach-ится к foreign sessions, не читает provider payload и не изменяет logger configuration.

## Guarded capture

`GuardedEtwCaptureService` выполняет следующий workflow:

1. получает inventory до capture;
2. вызывает существующий bounded `EtwTelemetryService.CaptureAsync`;
3. фиксирует backend, duration, failure text и session counts;
4. классифицирует fallback best-effort способом;
5. только при типизированном name collision выполняет один retry после короткой задержки;
6. возвращает `EtwGuardedCaptureResult`;
7. UI сохраняет обычный `EtwCaptureResult` в существующий SQLite archive.

Классификация включает:

- `NotElevated`;
- `AccessDenied`;
- `NameCollision`;
- `ResourceLimit`;
- `SessionUnavailable`;
- `Unknown`.

Она является диагностической. Неизвестные сообщения не получают speculative interpretation.

## Foreign-session protection

Guarded Capture не вызывает stop/restart для session names из inventory. Сторонние ETW sessions только отображаются в отчёте.

Foreign-session policy:

- no automatic attach;
- no automatic stop;
- no restart;
- no provider changes;
- no logger-limit changes.

## Ограниченный захват и принадлежность сессий

`BoundedEventBuffer` хранит не более PORTSENTINEL_EVENT_LIMIT событий (5000 по умолчанию, 1–100000).
После заполнения новые callbacks считаются отброшенными. Отдельно учитывается показатель EventsLost от ETW. При fallback он неизвестен.
Временная метка берётся из события ETW. При незавершённом обработчике результат не считается успешным ETW-захватом.

`EtwSessionRegistry` регистрирует фактически созданные сессии. Префикс не является доказательством.
Cleanup проверяет PID и время запуска процесса, запись в реестре, наличие сессии и повторно проверяет владельца.
Старые и неизвестные сессии не останавливаются. При отказе проверки операция пропускается.

## Reports

Session Guard создаёт два типа отчётов:

- inventory JSON schema v1 / Markdown;
- guarded-capture diagnostics JSON schema v1 / Markdown.

Diagnostics содержат capture summary, попытки, failure kind, optional native code, inventory counters и foreign-session policy. Network events отдельно сохраняются в обычном telemetry archive.

## Archive compatibility

Версия 0.5.9 не меняет SQLite schema. Guarded Capture сохраняется как обычная запись `telemetry_captures` и связанные `telemetry_events`.

Поэтому результат доступен в:

- Timeline Explorer;
- Network Coverage;
- Connection Health;
- archive search/comparison;
- retention operations.

## Existing layers

Вложенный `PortSentinelV57App` сохраняет:

- Installer Watch baseline/watch workflow;
- Timeline Explorer pagination;
- TCP4/TCP6/UDP4/UDP6 coverage;
- Connection Health;
- archive operations;
- sessions, explainable rules и legacy network tools.

## Privacy boundary

PortSentinel работает только с session names и network metadata. Он не собирает и не сохраняет:

- packet payload;
- HTTP body;
- cookies или credentials;
- tokens;
- decrypted TLS content.

## Зависимости

- `.NET 8 / net8.0-windows`;
- `Microsoft.Diagnostics.Tracing.TraceEvent` для ETW controller/parser и session inventory;
- `Microsoft.Data.Sqlite` для local archive;
- Windows IP Helper API и Toolhelp32 через P/Invoke.
