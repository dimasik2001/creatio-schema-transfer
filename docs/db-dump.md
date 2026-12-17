# cst — дамп БД Creatio (режим `db-dump`)

Статус (2026-11-28, не закоммичено, ветка `db-transfer`): CLI и UI (главное меню → Database dump) для MSSql; источник —
стенд через CstGate или прямое подключение к БД; дамп creatio-dev восстановлен в пустую БД и сверен с источником (п. 9);
creatio-dev запускался на копии (п. 9).

## 1. Что и зачем

Копия **всей** БД стенда Creatio, из которой можно поднять **рабочий Creatio на пустой БД** (решение пользователя
2026-11-28). Отличие от бекапа СУБД: самые большие таблицы можно оставить без строк или с частью строк, а ссылки на них
cst держит согласованными. Источник читается по HTTP через CstGate (как db-export) **или напрямую по строке
подключения** (п. 2a); приёмник — пустая БД, в которую cst пишет напрямую по строке подключения (Creatio там ещё нет).

Решения пользователя (2026-11-28):
1. Приёмник — полностью пустая БД; результат — рабочий Creatio. Поэтому переносится и **структура** (таблицы, ключи,
   индексы, FK, представления, процедуры, функции, триггеры, типы, последовательности) — это отменяет «только данные,
   без DDL» из db-transfer для этого режима.
2. Запись в приёмник — по строке подключения (`--connection` или `CST_DUMP_CONNECTION`).
3. По умолчанию в дампе все таблицы; большие только помечаются, пользователь сам исключает лишнее.
4. Ссылки на исключённую таблицу: на выбор — **взять только нужные строки** (pull) или **обнулить ссылку** (null).
5. Метаданные конфигурации (SysSchema*, SysPackage*, SysLocalizableValue…): без них Creatio не работает. Они
   помечены категорией `config`, исключать их можно, но на свой риск.

Движок: пока только **MSSql → MSSql** (тот же движок; перенос структуры между движками невозможен — у Creatio на
PostgreSQL свои функции и типы). PostgreSQL — следующий этап (pg_catalog, `pg_get_*def`, COPY через Npgsql).

## 2. Команды

```text
cst db-dump-tables  (--env <src> | --source-connection "<cs>") [--out <plan.txt>]   таблицы: строки, МБ, категория, ссылки
cst db-dump         (--env <src> | --source-connection "<cs>") [--plan <plan.txt>] (--out <dump.zip> | --preview)
cst db-dump-inspect --archive <dump.zip>
cst db-dump-restore --archive <dump.zip> [--connection "<cs>"] [--dry-run]
```
- `--preview` считает всё до чтения данных: какие строки останутся в исключённых таблицах и какие ссылки на них идут
  (сгруппированы: `CreatedById of 964 tables pull`). ~6 с на dev.
- `db-dump-restore` отказывается писать в непустую БД (`sys.objects` с is_ms_shipped = 0 → exit 2). `--dry-run` —
  только проверки (подключение, пустота, движок, collation / compatibility level / READ_COMMITTED_SNAPSHOT).
- Коды выхода: 1 конфиг/аргументы, 2 валидация (нет таблицы из плана, NOT NULL-колонка с политикой null, непустая БД),
  4 часть объектов не создалась (данные залиты, ошибки перечислены), 10 прочее.

## 2a. Прямое подключение к источнику (решение пользователя 2026-11-28)

`--source-connection "<cs>"` (или переменная `CST_DUMP_SOURCE_CONNECTION`, если не задан `--env`) — cst читает SQL Server
источника напрямую (`DirectDumpSource`), без Creatio и CstGate. Тот же SQL, что идёт в шлюз, выполняется в
SqlConnection; таблицы читаются одним запросом с потоковым чтением (без страниц и ORDER BY); значения пишутся тем же
текстом, что пишет шлюз, — архив тот же. Все запросы — в **одной транзакции SNAPSHOT**, если у БД включено
`ALLOW_SNAPSHOT_ISOLATION` (согласованный снимок работающего стенда); иначе READ COMMITTED и предупреждение в дампе.
Шлюз остаётся для стендов, где доступа к БД нет. Интерфейс источника — `IDumpSource` (`GateDumpSource`, `DirectDumpSource`).

Замер на creatio-dev (тот же план): через шлюз 82 с, напрямую 30 с (CLI) / 23 с (UI); архивы совпали: структура,
200 658 extended properties и 1506 из 1510 таблиц по содержимому (4 — журналы dev, менявшиеся между дампами:
QRTZ_*, SysProcessLog, SysProcessElementLog).

## 2b. UI: главное меню → Database dump

Главное меню: Export · Import · Restore · Table data · **Database dump** · Language · Quit (в сценариях Language = 5×Down,
Quit = 6×Down; все `.keys` обновлены). Код: `Ui/DumpFlows.cs`, `Ui/DumpSources.cs`.
- **Dump a database**: источник — «A stand, through CstGate» (выбор стенда, проверка/установка шлюза как в Table data)
  или «Direct connection» (подключения из appsettings.json `"DbConnections": { "имя": "строка" }`, переменная
  `CST_DUMP_SOURCE_CONNECTION` или ввод строки скрыто) → Select / Load a plan → список таблиц (все отмечены, по размеру:
  строки, размер, категория config/log/data, «large», ← сколько колонок ссылается, режим; Space: full → needed → null;
  Ctrl+L — только большие и исключённые; ввод текста — фильтр) → итог: план, объём полных таблиц, предупреждение об
  исключённых таблицах конфигурации; шаги Dump archive / Preview (таблица: что остаётся и кто ссылается) / Table mode
  (full, needed, null, top N, where) / References (pull или null для одной ссылки или `*.Column`) / Tables / Save plan.
  После дампа — «Restore it into an empty database now».
- **Restore a dump**: архив (недавние и `<папка настроек>\dumps\*.zip`) → состав → БД-приёмник (подключения из
  `DbConnections`, `CST_DUMP_CONNECTION` или ввод скрыто) → проверка (пустая ли, collation и т.д.) → «Restore the dump
  into …?» (по умолчанию No) → прогресс → итог.
- Файлы: планы — `<папка настроек>\dump-plans\`, дампы — `dumps\`; недавние — `cst.ui-state.json` (`RecentDumpPlans`,
  `RecentDumps`). Строки подключения в state не сохраняются.
- Сценарии: `dump-direct.keys` (прямой дамп dev, ConfActivityLog → null через список, превью, архив),
  `dump-gate-preview.keys` (через шлюз, Ctrl+L, SysImage → needed, превью), `dump-refs.keys` (кто ссылается на SysImage,
  режим на уровне, уровень глубже, возврат с фильтром), `dump-restore.keys` (последний дамп в пустую
  БД из `CST_DUMP_CONNECTION`). Прогнаны 2026-11-28 на dev: все дошли до выхода; restore через UI — 1510 таблиц,
  1 662 336 строк, 200 658 свойств за 510 с, объектов в БД 14 178 = как у dev. Регресс: `lang-uk`, `export-summary`.

## 3. План дампа

Всё, что не перечислено, идёт целиком. `db-dump-tables --out` пишет план с закомментированными большими таблицами
(≥ `DbData.LargeTableMb`), журналы предлагает как `null`, остальное как `needed`:

```text
exclude:
 - ConfActivityLog       null                        # строк нет, ссылки на неё → NULL
 - SysFile               needed                      # только строки, на которые ссылается дамп (по умолчанию)
 - EmailTemplate         top 10 by CreatedOn desc    # эти строки + нужные
 - Activity              where CreatedOn > '2026-01-01'
refs:
 - ActivityFile.SysFileId  null                      # своя политика для одной ссылки: pull | null
 - *.CreatedById           pull
```

## 4. Связи (главное)

**Граф ссылок** — одним запросом из `SysEntitySchemaReference` (метаданные Creatio: lookup-колонки, включая «слабые» без
FK, например CreatedBy; на dev 4146 ссылок) + однoколоночные физические FK на `Id` (`sys.foreign_keys`, 2175). Колонка
lookup `X` = физическая `XId`. По runtime-схемам (1500 запросов) не ходим.

**Политики** для ссылки `T.C → X`, где X не целиком:
- `pull` (по умолчанию для `needed`/`top`/`where`) — строки X, на которые ссылается дамп, попадают в дамп;
- `null` (по умолчанию для режима `null`) — значение, которого нет среди сохранённых строк X, пишется как NULL
  (счётчик в manifest `nulled`). Для NOT NULL-колонки null запрещён: экспорт останавливается с подсказкой
  («pull или исключите T»).

**Замыкание** считается только по Id, до чтения данных: (1) Id из top/where; (2) для ссылок из полных таблиц —
`SELECT C FROM T1 UNION SELECT C FROM T2 …` (по 50 ссылок в запросе, дедупликация на сервере); (3) новые строки
неполной таблицы могут ссылаться на другие неполные — `SELECT DISTINCT C FROM X WHERE Id IN (…)` до тех пор, пока
ничего не прибавляется. Ссылки на строки, которых нет и на источнике («висячие»), остаются как есть.

**Ссылки из представлений** (сущности Creatio на view) с 2026-12-04 по умолчанию не используются (см. п. 5a); раньше
cst выполнял каждое представление (`SELECT DISTINCT col FROM view`) — так нашлись 30 ссылок `VwProcessLib` на 3 строки
SysImage при проверке restore. Включить для одной колонки: `refs: - View.Column pull`.

**Права и переводы**: `Sys<X>Right` / `Sys<X>Lcz` неполной X не тянут X целиком (их `RecordId` → X исключено из графа),
а сами берут только строки сохранённых записей X (`rows of X`).

**Ссылки внутри полных таблиц** не трогаются: копия такая же, как источник.

Ограничение: снимок не согласован (таблицы читаются по очереди). Если стенд в работе и FK на приёмнике не создаётся на
новых строках, restore создаёт его `WITH NOCHECK` и пишет предупреждение.

## 5. Структура (MsSqlSchemaReader)

Читается из системных представлений через шлюз и превращается в DDL:
- до таблиц: схемы, пользовательские типы (alias и table types с PK), последовательности (START WITH = следующее значение);
- таблицы: колонки с типами, COLLATE, IDENTITY (+ `DBCC CHECKIDENT RESEED` к текущему значению источника), вычисляемые
  колонки, DEFAULT-ограничения с их именами, ROWGUIDCOL, SPARSE и **первичный ключ** (в CREATE TABLE — строки грузятся в него);
- после данных: прочие индексы (INCLUDE, фильтр, IGNORE_DUP_KEY, отключённые), UNIQUE, CHECK, FK (с действиями ON
  DELETE/UPDATE, доверенные — WITH CHECK, иначе WITH NOCHECK, отключённые — NOCHECK), синонимы, модули (V, P, FN, IF, TF,
  TR — с их ANSI_NULLS/QUOTED_IDENTIFIER, порядок неизвестен → повторяются, пока создаются), индексы представлений,
  DDL-триггеры БД, отключение триггеров, порядок триггеров (sp_settriggerorder);
- **extended properties** (БД, схемы, типы, объекты, колонки, параметры, индексы, ограничения, триггеры) — отдельным
  файлом `schema/extended-properties.ndjson`, на приёмнике `sp_addextendedproperty` пачками по 500 в 4 соединения, с
  исходным типом значения. Creatio хранит там свои метаданные `TS.*` (TS.EntitySchemaColumn.UId, TS.ConstraintName,
  TS.ActionType…; 200 658 на dev), их читает обновление структуры БД — без них копия не та же БД. Найдено сверкой
  после первой версии, где они не переносились.
- не переносится (предупреждение в дампе): columnstore, XML/spatial, full-text индексы, CLR-сборки, зашифрованные
  модули, пользователи и роли БД, явные права, пользовательская статистика, секционирование (на dev ничего этого нет).
  Последовательности: в копии current_value на 1 больше, чем на источнике, но следующее значение то же (START WITH =
  следующее значение, у новой последовательности current_value = START до первого использования).

## 5a. Память и прогресс (2026-12-04, после дампа прода на 19 ГБ)

**OutOfMemoryException на проде.** Пользователь снимал дамп прода (~19 ГБ) через шлюз; cst упал в замыкании ссылок
(`DumpExporter.CloseAsync`, запрос `SELECT DISTINCT … FROM <view>`): запросы, собирающие Id для невзятых таблиц,
возвращали ВЕСЬ набор одним ответом. CstGate буферизует ответ целиком в процессе Creatio (MemoryStream), cst держал его
несколько раз (gzip-байты, распакованные байты, строка UTF-16, дерево JsonNode) — на миллионах Id это гигабайты, и
опасно и для прода. Исправлено: все такие запросы (top/where своих строк, ссылки из полных таблиц UNION по 50, ссылки из
представлений) читаются keyset-страницами по самому значению (`… > @after ORDER BY v`, условие подставляется в каждую
ветку UNION; с индексом на колонке это seek). Размер страницы — `DbData.DumpIdPage` (по умолчанию 200 000). Проверено на
dev: страницы по 50 (179 запросов) и по 200 000 дают одинаковый результат.

**«needed» тянет почти всю таблицу** (≥ 90 % строк таблицы от 10 000 строк): в превью «(~all)», в дампе — предупреждение
«исключение почти ничего не экономит, возьмите таблицу целиком или поставьте ссылкам null».

**Прогресс записи данных.** Объём работы — оценка в байтах: полная таблица весит свой размер в БД, невзятая — долю своих
нужных строк (компаньоны — долю строк главной таблицы), минимум 64 КБ на таблицу; ход — доля записанных строк таблицы.
`DumpExporter.DataProgress` (`DumpProgress`). UI: полоса Spectre — подпись фиксированной ширины (`FixedDescriptionColumn`,
иначе полоса прыгает), %, прошло, осталось (Spectre считает по скорости); до данных (структура, ссылки) полоса
неопределённая и показывает шаг. CLI: строка `NN.N%  elapsed m:ss, ~m:ss left  [i/n] Table: rows` не чаще раза в 10 с.
На dev: на 15 % оценка ~0:56, фактически данные — 0:39 (оценка уточняется по ходу).

**Ссылки из представлений выключены по умолчанию (решение пользователя 2026-12-04).** Представление — проекция без
своих строк: на целевой БД оно посчитается из того, что там окажется, а целостность держат ссылки из таблиц. На проде
дамп долго выполнял `ELVwFinApplicationStageHistory.ActivityId → Activity` ради ссылок, уже проверенных по таблицам.
Теперь ссылка из представления используется только по явному `refs: - <View>.<Column> pull` (тогда представление
выполняется на источнике страницами и его значения подтягиваются). Без этого — пример dev: `VwProcessLib.StartOptionsImageId`
(Id картинок из функции) не тянет 3 строки SysImage, у процессов в списке не будет этих иконок; SysImage 242 вместо 245,
Contact те же 13 (представления не добавляли ни одного контакта). Промежуточный вариант (перенос «прозрачных» колонок на
базовые таблицы через `sys.dm_exec_describe_first_result_set`) сделан и снят тем же днём как ненужный.

## 6. Архив

`data/<schema>.<table>/NNNNNN.ndjson` (строка = JSON-массив значений в порядке `LoadColumns`, ≤ 50 000 строк /
128 МБ на файл, Fastest-сжатие), `plan.txt`, `manifest.json` (kind `db-dump`, format 1, пишется последним: без него
архив считается недописанным). Экспорт потоковый: страница за страницей (keyset по Id, по составному PK — OFFSET,
без PK — одним запросом), размер страницы от средней длины строки (`DbData.DumpPageMb` = 16, `DumpPageRows` = 20 000).

## 7. Restore

1. Проверки (пустая БД, движок); предупреждения о collation, compatibility level, READ_COMMITTED_SNAPSHOT с готовым
   `ALTER DATABASE`.
2. Схемы/типы/последовательности → CREATE TABLE с PK.
3. `SqlBulkCopy` (KeepIdentity, KeepNulls, TableLock; триггеры и CHECK не срабатывают) пачками 5000 строк / 32 МБ,
   затем reseed identity.
4. Индексы → CHECK → FK (не прошёл — WITH NOCHECK + предупреждение) → синонимы → модули (повтор) → индексы представлений
   → DDL-триггеры → отключения.

Отката нет: БД была пустой — при ошибке её пересоздают и запускают снова. После restore: ConnectionStrings.config
приложения на эту БД, папка приложения с той же конфигурацией (Terrasoft.Configuration, Pkg при FSM), сброс Redis.

## 8. Код

`src/Cst/Dump/`: `DumpModel.cs` (manifest, план), `MsSqlSchemaReader.cs`, `DumpCatalog.cs` (размеры, категории, граф,
companions), `DumpExporter.cs` (замыкание, превью, потоковый экспорт), `DumpArchive.cs`, `DumpRestorer.cs`;
`DumpSource.cs` (шлюз / прямое подключение); CLI — `src/Cst/DumpCli.cs`; UI — `Ui/DumpFlows.cs`, `Ui/DumpSources.cs`.
Драйвер: Microsoft.Data.SqlClient 7.1.2 (exe; нативная SNI.dll внутри single-file exe, `IncludeNativeLibrariesForSelfExtract`),
System.Data.SqlClient (net48).

## 9. Проверено (creatio-dev, 10.0.0.801, MSSql 2022, 1510 таблиц, 2 ГБ)

- `db-dump-tables`: 11 таблиц ≥ 25 МБ, из них 10 — config (SysLocalizableValue 1,05 ГБ), 1 журнал (ConfActivityLog).
- `--preview` плана с режимами null/needed/top/where и Contact `where` — 6 с; Contact: 2 строки по условию, всего 13
  (CreatedBy/ModifiedBy 964 таблиц), SysImage: 5 по top, 242 нужных; SysContactRight пошёл за Contact.

Restore (2026-11-28) в пустую БД `cst_dump_test` на том же SQL Server 2022 (Docker `creatio-mssql`, collation
Latin1_General_CI_AI, compat 110 как у dev), план с режимами null/needed/top/where:
- 1510 таблиц, 1 662 220 строк, 8734 объекта за 163 с, без ошибок и предупреждений.
- Объекты один в один с источником: U 1510, PK 1504, F 2175 (все доверенные, ни одного NOCHECK), D 8659, C 8, V 105,
  P 79, FN 20, TF 2, TR 112, SO 4; индексов 7731 = 7731.
- Данные: 1495 из 1510 таблиц совпали по числу строк и `CHECKSUM_AGG(BINARY_CHECKSUM(*))`; 9 отличаются по плану
  (исключённые, `rows of`, обнулённые `ActivityId`), 6 — потому что dev работал после дампа (QRTZ_*, SysUserSession,
  SysOperationAudit, ActiveUsersStatistics).
- Связи: по 2218 ссылкам на урезанные Contact/SysImage/Activity висячих значений в копии ровно столько же, сколько в
  источнике (772 553 — CreatedBy/ModifiedBy базовой поставки на несуществующие контакты), новых нет.
- Найдено и исправлено: 2 процедуры с `WITH (NOEXPAND)` падали — индексы представлений создавались после модулей; теперь
  модули, индексы представлений и DDL-триггеры идут одним циклом повторов. Ссылки из представлений (см. п. 4).
- Детальная сверка объектов (2-й прогон): тексты всех 318 модулей совпадают (с ANSI_NULLS/QUOTED_IDENTIFIER);
  триггеры — 112 = 112, отключённых 6 = 6, INSTEAD OF 38 = 38, 155 пар «триггер, таблица, событие» совпали; identity
  2/2 с тем же текущим значением; пользовательских типов 3 = 3; схема tsPartitioning есть.
- Extended properties (3-й прогон, после добавления): 200 658 = 200 658, сравнение (класс, объект, колонка/индекс,
  имя, значение, тип значения) — 0 расхождений. Restore с ними — 485 с (свойства ~5 мин; в одно соединение было ~7,5).
- `InvariantGlobalization` в exe выключен: Microsoft.Data.SqlClient в этом режиме не открывает соединение;
  Program.cs ставит InvariantCulture, поведение форматирования прежнее.

Запуск creatio-dev на копии (2026-11-28): ConnectionStrings.config → `cst_dump_test` (оригинал —
`ConnectionStrings.config.cst-backup-20261128`), FLUSHDB Redis db 1, `clio restart-web-app`: приложение поднялось за
секунды, CstGate показывает БД `cst_dump_test`, вход Supervisor по API, DataService (контакты с lookup) и список пакетов
(184) работают; в Error.log только ошибки, которые dev пишет при каждом старте с 19.11. Интерфейс в браузере не
проверялся (нужен вход с паролем).

Проверка копии из прямого дампа (`cst_dump_ui`) с запуском creatio-dev на ней (2026-11-28, по просьбе пользователя):
- переключение: ConnectionStrings.config → `cst_dump_ui`, FLUSHDB Redis db 1, `clio restart-web-app --wait-ready` — готово
  с первой попытки; `ping-app`, `healthcheck` OK; `execute-sql-script`: 1510 таблиц, 7071 схема, 109 SysAdminUnit,
  200 658 extended properties; `list-packages` — 184; DataService (контакты с lookup Account/Type, кириллица) — OK;
- пакет `UtkDumpCheck` (`clio create-package`, зависит от Custom) с C# веб-сервисом `UtkDumpCheckService`
  (`create-schema`, `compile-package` — Terrasoft.Configuration собрался на копии): `Ping` (БД cst_dump_ui, Supervisor,
  ядро 10.0.0.801), `CountRows` через ESQ (Contact 13, SysSchema 7072, SysImage 347), `CreateContact` через Entity.Save —
  контакты записались. FSM-ловушка: схема, созданная только в БД, не компилируется, пока её нет в Pkg; общий
  pkg-to-file-system не делался (в папке dev незакоммиченные правки), пакет скачан `pull-pkg` и распакован в
  `Pkg\UtkDumpCheck`. Сырой SQL-текст из кода конфигурации (`DBExecutor.ExecuteReader`) платформа отклоняет («Access is
  denied») — это её защита, не копия;
- CrtProcessBuilder (`clio install-process-builder`, с согласия пользователя) и два БП без кода (`create-business-process`,
  компиляция не нужна): `UtkDumpCheckCountProcess` (Read data count Contact → ContactCount) и `UtkDumpCheckAddProcess`
  (Add data Contact с именем из параметра → NewContactId). Запуск `ProcessEngineService.svc/<Name>/Execute?ResultParameterName=…`:
  14 → контакт создан (Id вернулся, CreatedBy Supervisor) → 15; оба экземпляра в SysProcessLog завершены.
- Побочные эффекты в ОБЩЕЙ папке приложения (её видит и родная БД dev): `Pkg\UtkDumpCheck`, `Pkg\CrtProcessBuilder`,
  пересобранный Terrasoft.Configuration. При возврате на БД creatio-dev: удалить эти две папки, вернуть
  ConnectionStrings.config из `.cst-backup-20261128`, FLUSHDB Redis db 1, перезапуск и компиляция конфигурации.

## 10. Дальше

- PostgreSQL (источник и приёмник).
- Ускорить запись extended properties (~5 мин из 8,5 на dev; 4 соединения дали мало — похоже, sp_addextendedproperty
  сериализуется на блокировках метаданных).
- Проверить интерфейс Creatio на копии в браузере.
