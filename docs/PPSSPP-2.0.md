# PPSSPP 2.0: что изменилось в Ad Hoc-подсистеме

Сравниваем наше состояние с тегом **v2.0** (`30ac244`) в `refs/ppsspp`. Базовая точка —
коммит **`6f90e74`** (2026-11-02), под который написаны `docs/PROTOCOL.md` и
`docs/RELAY.md` (в `PROTOCOL.md:5` так и записано: «формат сверен с `master` на
2026-11-02»). С тех пор Ad Hoc-часть переписана местами сильно: ≈1000 изменённых строк в
одном `sceNetAdhoc.cpp`, появился UDP-транспорт и сглаживание границ PTP-блоков на стороне
релея. Нам это важно потому, что наш сервер (`27312`/`27313`) должен совпадать с тем, что
клиент присылает и ждёт в ответ, а изменилось не только окружение протокола, но и
**поведение** клиента вокруг него: когда он видит пиров, когда отдаёт игре данные, как
читает PTP-блоки. Плюс появились жёсткие лимиты на то, что присылает **сервер**.

Смотрели: `Core/HLE/proAdhocServer.{h,cpp}`, `proAdhoc.{h,cpp}`, `AdhocTransport*.{h,cpp}`,
`sceNetAdhoc.cpp`, `ext/aemu_postoffice` (сабмодуль), `assets/adhoc-servers.json`,
`docs/adhoc-multiplayer-testing.md`, `Tools/adhoc_session.py`, `Tools/adhoc_multi.py`.

## Изменённые файлы

`git diff --numstat 6f90e74 v2.0`:

| Файл | Строк | Что |
|---|---|---|
| `Core/HLE/sceNetAdhoc.cpp` | +784 / −203 | PDP/PTP-семантика, `sceNetAdhocDiscover` с нуля, скрытие пиров на 1,23 с |
| `Core/HLE/AdhocTransportRelay.cpp` | +103 / −44 | block boundary mode, очередь PTP-блоков |
| `Core/HLE/proAdhoc.cpp` | +82 / −35 | задержка видимости пира, лимиты списков, итеративные free |
| `Core/HLE/proAdhocServer.cpp` | +27 / −13 | лимит соединений с одного IP, дедлайн логина, NUL в нике |
| `Core/HLE/proAdhocServer.h` | +9 | `SERVER_LOGIN_TIMEOUT`, `SERVER_USER_MAXIMUM_PER_IP`, `connected_at` |
| `Core/HLE/proAdhoc.h` | +13 | `visible_at`, `ptpNoSendBuffer`, `MAX_ADHOC_*` |
| `Core/HLE/AdhocTransport.h` | −4 | убран `DoBlockingPtpSend` из интерфейса |
| `ext/aemu_postoffice` | сабмодуль | `0b2d4e1` → `5605688`: block boundary mode, запрет блока `size=0` |
| `assets/adhoc-servers.json` | +58 / −59 | только состав/порядок серверов, схема та же |
| `Tools/adhoc_session.py` | +307 / −22 | то же в коде харнесса |
| `docs/adhoc-multiplayer-testing.md` | +68 / −8 | `ref`, `if`, `--savedata`, `attach`, `--adb` |

`proAdhoc.cpp` и `proAdhocServer.h` в исходном списке не значились, но менялись — и дают самые
заметные для нас эффекты (§3).

## 1. Серверная часть control-протокола: формат не менялся

`git diff 6f90e74 v2.0 -- Core/HLE/proAdhocServer.cpp` не трогает ни один опкод, ни одну
структуру пакета, ни одну проверку имён групп/ников. В `proAdhoc.h` добавления касаются
только внутренних структур (`SceNetAdhocctlPeerInfo`, `AdhocSocket`) и новых `#define`;
проволочные `PACK`-структуры LOGIN/CONNECT/SCAN/CHAT не изменились. То же в сабмодуле: в
`ext/aemu_postoffice` между коммитами нет правок в `adhocctl/` — только `client/enet.c`,
`client/postoffice.c`, `postoffice_client.h`, `postoffice_mem.h`.

Поменялась жёсткость самого встроенного сервера PPSSPP:

- **Лимит соединений с одного IP (16):** `if (sameIP < SERVER_USER_MAXIMUM_PER_IP)`
  (`proAdhocServer.cpp:522`, константа `proAdhocServer.h:46`). Раньше второй клиент с того
  же IP только логировался. У нас то же самое: `MaxUsersPerIp = 16` (`Config.cs:26`), отказ в
  `AdhocServer.cs:275`.
- **Дедлайн логина:** соединение без LOGIN живёт не дольше 30 с, даже если что-то шлёт
  (`SERVER_LOGIN_TIMEOUT`, `proAdhocServer.h:43`; отсчёт от `connected_at` из `accept`,
  `proAdhocServer.cpp:545`, проверка в `:1244`). У нас только общий простой
  (`UserTimeoutSec = 25`, `Config.cs:27`) — клиент, который шлёт PING, но не логинится, живёт
  бесконечно.
- **Ник в LOGIN обрезается по NUL** (`proAdhocServer.cpp:574`): клиент не обязан присылать
  терминированную строку, а сервер печатает её через `%s`. У нас закрыто
  `Util.FixedUtf8ToString` + `Util.Clean(..., 64)` (`AdhocServer.cs:533`, `:553`).
- **Неизвестный product code больше не заносится в список** (`:1395-1411`): раньше он
  дописывался в `productids` на каждый новый код, то есть список рос от любого клиента.

**Вывод:** на проводе control-протокол для нас не изменился. Из четырёх новых серверных
правил два у нас уже есть (лимит на IP, чистка ника), два не критичны (дедлайн логина,
список product code'ов).

## 2. Block boundary mode в релее

Причина — в комментарии `AdhocTransportRelay.cpp:282-288`: PSP отдаёт back-to-back
PTP-отправки примерно через 1 мс друг от друга (0,95 мс + 0,65 мкс на байт), поэтому
принимающая игра, которая поллит быстро, видит их по одной. Если релей («postoffice») отдаёт
всё пришедшее одной пачкой — Capcom Classics Collection Reloaded (Street Fighter II) на этом
ломается.

Как сделано: релейная PTP-сессия открывается в новом режиме (`ptp_accept(..., true, true,
...)` и `ptp_connect_v4(..., true, ...)` — флаг `block_boundary_mode`,
`AdhocTransportRelay.cpp:491`, `:699`), и `ptp_peek_next_size` отдаёт размер **ровно одного**
блока. Блоки ложатся в локальную очередь `RelayPtpQueue`/`RelayPtpBlock` (`:289-299`),
которую наполняет `fillRelayPtpQueue` (`:308`), а читаемым блок становится не раньше
предыдущего плюс тот же зазор:

```cpp
// AdhocTransportRelay.cpp:330
u64 now = CoreTiming::GetGlobalTimeUsScaled();
block.readableAt = now;
if (queue.lastReadableAt != 0) {
    block.readableAt = std::max(now, queue.lastReadableAt + 950 + (u64)len * 13 / 20);
}
```

`relayPtpReadable` (`:342`) считает, сколько уже можно отдать, `ptp_recv_postoffice` (`:377`)
копирует из очереди по границам блоков. Очередь ограничена `buffer_size` сокета (`:310`):
игра не читает — релей перестаёт вычитывать из пост-офиса, и отправитель упирается в свой
буфер (прежний backpressure сохранён). Наполнение идёт и в `Poll()` (`:555`), и в
`PtpUpdateRecvStat` (`:903`), поэтому `rcv_sb_cc` в `GetPtpStat` теперь показывает
**читаемые** байты, а не всё, что лежит в буфере. `DoBlockingPtpSend` удалён из
`AdhocTransport`: отправка целиком переехала в `sceNetAdhoc.cpp` (`ptpQueueSend`), транспорт
только «положи в пост-офис».

**Что видит сервер.** Формат не изменился: тот же поток `u32 size | payload` (little-endian),
границы задаёт отправитель, каждый вызов `ptp_send` — один блок. Наш релей
(`RelayServer.cs:791`, `RelayRaw` — сырой насос байт) менять ничего не должен: он не создаёт
и не режет блоки, а сохраняет их байт-в-байт. Меняются темп и обратная связь: клиент
вычитывает из пост-офиса примерно на `buffer_size` вперёд игры и отпускает блоки по одному с
шагом ~1 мс, а перед чтением делает `peek` **целого блока** с заголовком — блок должен прийти
в сокет целиком (при лимите `AEMU_POSTOFFICE_PTP_BLOCK_MAX = 50 KiB`,
`ext/aemu_postoffice/aemu_postoffice_packets.h`, это до ~35 TCP-сегментов).

Важное из сабмодуля (`0b2d4e1` → `5605688`): `ptp_send(..., len == 0)` теперь ошибка;
**блок с `size == 0`, пришедший от релея, убивает сессию** — и в обычном режиме
(`client/postoffice.c`, `ptp_drain_blocks_to_ring_buf`), и в block boundary mode; блок больше
`AEMU_POSTOFFICE_PTP_BLOCK_MAX` — тоже; в block boundary mode при нехватке места приём
отдаёт `SESSION_DATA_TRUNC` и нужный размер. Значит нашему релею **нельзя** вставлять в
PTP-поток собственные кадры: ни keepalive, ни пустой блок «для проталкивания», ни
пересчитанный заголовок. Сейчас он этого не делает — это и надо записать в `RELAY.md` как
правило.

## 3. `sceNetAdhoc.cpp`: что касается сервера

### Пиры появляются в списке не сразу (1,23 с)

```cpp
// Core/HLE/proAdhoc.cpp:251
static const u64 PEER_VISIBLE_DELAY_US = 1230000;
static const u64 PEER_GONE_DELAY_US = 11000;
```

`addFriend` ставит `visible_at = now + 1,23 с` (`proAdhoc.cpp:311`), `isPeerVisible`
(`:1922`) фильтрует `sceNetAdhocctlGetPeerList`/`GetPeerInfo` и `getVisiblePeerCount`
(`sceNetAdhoc.cpp:5289`, `:5320`); вышедший пир виден ещё 11 мс после DISCONNECT. Причина: на
реальном PSP присоединившийся и хост видят друг друга примерно через 1,23 с после Join, а
сервер сообщает обоим сразу — отсчёт идёт от того, что сказал сервер. Для нас: **доска и
логи показывают игрока в группе раньше, чем его видит игра**, поэтому эвристики «игрок один в
группе N секунд» (`AdhocServer.cs:807`) должны иметь порог больше 1,23 с.

### PDP: данные от «ещё не видимого» пира придерживаются

```cpp
// Core/HLE/sceNetAdhoc.cpp:1026
static bool pdpSenderNotListedYet(const SceNetEtherAddr &mac) {
    std::lock_guard<std::recursive_mutex> guard(peerlock);
    SceNetAdhocctlPeerInfo *peer = findFriend((SceNetEtherAddr *)&mac);
    return peer != NULL && peer->last_recv != 0 && CoreTiming::GetGlobalTimeUsScaled() < peer->visible_at + PDP_AFTER_LISTED_US;
}
```

Дейтаграммы такого пира не отбрасываются, а копятся в `PdpQueue::held` (лимит —
`buffer_size` сокета, `:1057`) и выдаются, когда пир стал видимым. Кадры Game Mode теперь
ограничены по размеру и длине очереди (`:993`, `:1005`), приём клампится к доступной памяти
(`sceNetAdhocPdpRecvSyscall`, `:5144`). Протокольно для нас ничего не меняется, но это
объясняет «игра вошла, сразу шлёт — и ~1,2 с тишины» и меньше трафика в релее в этом окне.

### PTP, порты, broadcast, matching

- `ptpQueueSend` (`:942`): `*len` при ошибке содержит, сколько реально ушло (включая
  `WOULD_BLOCK`/`TIMEOUT`), при `DISCONNECTED` — 0; в релее это больше мелких блоков, но поток
  байт тот же. `ptpNoSendBuffer` (`proAdhoc.h:342`, при `bufsize == 0`, `:4041`, `:4515`) —
  такой сокет не отправит ничего.
- Разрыв: `ptpPeerGone`/`relayDisabled` (`AdhocTransportRelay.cpp:244`) — вне группы отправка
  «успешна и уходит в никуда»; при смерти сессии релей отдаёт `SOCKET_ERROR` →
  `DISCONNECTED`. После DISCONNECT мы обязаны **закрывать** PTP-сессии, а не держать их до
  `lifetimeSeconds`; то, что пришло до закрытия, всё равно доставляется (`:380-385`).
- Порты и port offset не менялись: `finalPortOffset`, `offset_port_simple`,
  `reverse_port_simple`, `ADHOC_GAMEMODE_PORT 31000` те же.
- Рассылка CONNECT/DISCONNECT на проводе та же, но клиент аккуратнее её обрабатывает:
  CONNECT для группы, в которую он не входит, игнорируется (`proAdhoc.cpp`, проверка
  `abandonedGroupJoins`/`NetAdhocctl_InServerGroup`), а списки ограничены —
  `MAX_ADHOC_FRIENDS 256` (`proAdhoc.h:264`, «Too many friends, ignoring»),
  `MAX_ADHOC_SCAN_GROUPS 256` (`:265`, обрезает **наш** ответ на SCAN),
  `MAX_MATCHING_PEERS 256` (`:267`). Сам `AdhocMatching` в диффе не менялся, но опирается на
  список пиров, поэтому задержка 1,23 с действует и на него.

### Новое: `sceNetAdhocDiscover` (переписан целиком)

Вместо заглушки — автомат состояний (`DiscoverStep`/`DiscoverPhase`, `sceNetAdhoc.cpp:5505`):
библиотека по очереди то сканирует и вступает в группу, то **создаёт** её сама, переключаясь
через случайные интервалы до 20 с (`DiscoverRandomDelay`, `:5650`), пока не увидит пира или
не истечёт `timeoutSec`. Для сервера это **циклы SCAN → CONNECT(create) → DISCONNECT → SCAN**
с периодом в секунды от одного клиента: всплески рассылок участникам группы, «фантомные»
группы в наших SCAN-ответах и на доске, живущие по несколько секунд, и необходимость дешёво
обрабатывать create+disconnect одного MAC подряд. Плюс `NetAdhocctl_Disconnect` (`:3086`)
больше не даёт послать второй DISCONNECT, пока не пришёл ответ на первый (от старых клиентов
дубли будут — терпимость к ним убирать нельзя).

### UDP

`AdhocUseUdp` (`Core/Config.cpp:1452`, по умолчанию `false`) и
`AdhocRelayModeEnetPdpReliable` (`:1454`, по умолчанию `true`) уходят в
`init_aemu_postoffice(netAdhocUseUdp)` (`sceNetAdhoc.cpp:1619`) и в
`create_adhocctl_v1_session_v4(..., useUdp)` (`proAdhoc.cpp:1520`): **и релей, и
control-канал** переезжают на ENet поверх UDP (сам протокол — тема отдельного документа).
При `AdhocUseUdp=1` наш сервер (TCP 27312/27313) клиента не увидит вообще.

## 4. `proAdhoc.h` и `assets/adhoc-servers.json`

Нового проволочного поля нет. Добавления в `proAdhoc.h`: `visible_at` в
`SceNetAdhocctlPeerInfo`, `ptpNoSendBuffer` в `AdhocSocket`, три лимита `MAX_ADHOC_*` и
объявления `isPeerVisible`/`getVisiblePeerCount`. Все три лимита — **ограничения на то, что
присылаем мы**: `MAX_ADHOC_FRIENDS 256` при нашем `MaxUsers = 256` (`Config.cs:25`) значит,
что группа из всех наших игроков уже упирается в предел клиента.

Схема списка серверов не изменилась: `name`, `host`, `ip`, `discord`, `web`, `location`,
`location-emoji`, `description`, `data_mode`, `status_data_json`, `status_data_json_2`,
`status_xml`, `status_web`, `icon` — тот же набор, что в `docs/SERVER_LIST.md:98-107`.
**Признака UDP-поддержки в списке нет**, поэтому ни в наш `/data.json`, ни в заявку на
добавление сервера добавлять нечего. В самом файле изменения только в составе: SWAENET
переехал на `https://132.226.189.224` (было `:8888`), у Andexplaystream убрали пустой `web`,
блок ArenaAnywhere переставлен ниже.

## 5. Харнессы в v2.0

`docs/adhoc-multiplayer-testing.md` обновлён, и в `Tools/adhoc_session.py` появилось полезное
для автотестов: `start` пишет свой `network.ini` (`proAdhocServer = 127.0.0.1`,
`AdhocServerRelayMode = 1`, `adhoc_session.py:262-264`), запускает N инстансов
`PPSSPPHeadless --realtime --lag-sync --debugger-run=0` и первому добавляет `--adhoc-server`
(`:305-306`); `attach [--adb --rect X,Y,W,H]` цепляется к уже запущенному PPSSPP с
`--debugger=PORT` и гоняет те же команды; `ref`/`until --slack/--or`/`if ... :` дают
устойчивые проверки экранов с `until_failed_N_history.png` при провале;
`--savedata`/`--savedata-dir` — прогон с конкретным сейвом; `--adhoc-delay/--jitter/--loss` —
имитация плохой сети.

Отдельно `Tools/adhoc_multi.py` — headless-прогон pspautotests `net/adhoc/pair/*`
(`ptpsegments`, `ptpsendlen`, `joinrace`, `vanish`, `gamemode`), в том числе `--relay` и
`--udp`. Это самый строгий тест для нашего релея: он проверяет границы блоков и поведение
при разрыве.

**Как прикрутить к нашему серверу.** Обе утилиты жёстко пишут `proAdhocServer = 127.0.0.1` и
поднимают встроенный сервер на первом инстансе. Варианты: копия `adhoc_session.py` в наших
`tools/` с заменой строки `:264` на `proAdhocServer = play.dartpower.xyz` и без
`--adhoc-server`; то же для `adhoc_multi.py` — тогда pspautotests валидируют наш релей
байт-в-байт (нужен полный клон с `pspautotests/` и собранный `PPSSPPHeadless`); для ручной
проверки — `adhoc_session.py attach` к двум PPSSPP с `--appendconfig=our-server.ini
--debugger=PORT`.

## Что делать нашему серверу

### (а) Совместимо — трогать не надо

- Опкоды, размеры и семантика control-протокола (LOGIN 144, CONNECT 9, DISCONNECT, SCAN,
  CHAT 65, ответы) — `PROTOCOL.md` остаётся верным.
- Формат пост-офиса: INIT 24 байта, PDP-заголовок `addr[8]|u16 port|u32 size`, PTP
  `u32 size|payload`, уведомления по 10 байт — без изменений.
- Port offset, `ADHOC_GAMEMODE_PORT`, `reverse_port_simple` — без изменений.
- Схема `adhoc-servers.json` и наш `/data.json` — новых полей нет; лимит 16 соединений с
  одного IP и обрезка ника у нас уже есть.
- Сырой насос PTP-байт (`RelayServer.cs:791`) — правильная реализация для block boundary
  mode; переписывать не нужно.

### (б) Требует правок в нашем коде

1. **Дедлайн логина.** `server.loginTimeoutSec` (30 с) от `accept`: сейчас сессия без LOGIN
   держится только общим простоем 25 с, а клиент с PING вместо LOGIN живёт бесконечно.
2. **Лимит на размер выдачи.** Не отдавать в одной SCAN-рассылке больше 256 групп и в CONNECT
   больше 256 пиров — всё сверх клиент молча отбрасывает. При `MaxUsers = 256` мы ровно на
   границе: поднимем конфиг — клиент начнёт терять пиров.
3. **Порог «игрок один в группе»** (`AdhocServer.cs:807`) — поднять выше 1,23 с (лучше 2-3 с),
   иначе предупреждение будет срабатывать до того, как игра увидит партнёра.
4. **Чистка рассылок.** Не рассылать CONNECT для тех, кого в группе уже нет, и не дублировать
   DISCONNECT: мёртвые записи копятся у клиента в списке (лимит 256) и занимают место живых.
5. **Discover-шум.** Проверить, что цикл create→disconnect одного MAC подряд не оставляет мусора
   в состоянии (группа, счётчики доски, «основатель»), и что доска выдерживает десятки таких
   циклов в минуту.
6. **Никаких кадров от себя в PTP-поток.** Ноль-размерный блок или блок > 50 KiB от релея
   убивает сессию у клиента; keepalive, если появится, — только на уровне INIT/notices.
7. **UDP (вне этой задачи).** При `AdhocUseUdp=1` клиент не приходит ни на 27312, ни на 27313.
   Пока это `false` по умолчанию — не блокер.

### (в) Документация

- `PROTOCOL.md` — раздел «поведение клиента»: видимость 1,23 с, уход 11 мс, лимиты 256/256,
  дедлайн логина 30 с и лимит 16 на IP как референсные значения встроенного сервера.
- `RELAY.md` — block boundary mode: границы задаёт отправитель, релей их не трогает; блоки до
  50 KiB; `size=0` запрещён; клиент вычитывает вперёд до `buffer_size` и отпускает ~1 блок/мс,
  поэтому backpressure наступает раньше; пауза из-за пейсинга не считается простоем (наши
  пороги 30 мин / 12 ч это покрывают).
- `SERVER_LIST.md` — отметить, что признака UDP в схеме v2.0 нет и `data_mode` остаётся
  единственным переключателем релея.
- `ARCHITECTURE.md` — Discover-циклы как штатный источник create/disconnect-шума.

## Риски

1. **Ложные тревоги на доске.** Из-за 1,23 с игрок «в группе», но игра его не видит: сообщения
   «ты один», «никто не подключился», «game share — всем один режим» при пороге меньше 1,3 с
   будут врать.
2. **Пустые/огромные PTP-кадры.** Появится паддинг, «нулевой» блок для flush или пересборка
   заголовка — v2.0-клиент закроет сессию, и это будет выглядеть как «сервер рвёт соединение».
3. **Замедление чтения.** Клиент держит до `buffer_size` в локальной очереди, потом отдаёт по
   блоку в ~1 мс. На узком канале раньше закрывается TCP-окно: если наши `sendTimeoutMs` (5 с)
   или эвристики «медленный клиент» сработают — порвём живую пару.
4. **`peek` целого блока.** Клиент не начнёт читать блок, пока не пришёл весь блок (до 50 KiB);
   любая задержка между заголовком и полезной нагрузкой станет задержкой всей игры.
5. **Лимит 256 в списке пиров.** В большой группе плюс мёртвые записи от старых рассылок клиент
   может упереться в `MAX_ADHOC_FRIENDS` и молча игнорировать новых пиров.
6. **Discover на публичном сервере.** Группы с именем игры создаются и разрушаются: на доске это
   мигающие «комнаты», а в счётчиках — рост созданных; считать надо по уникальным сессиям.
7. **UDP-клиенты невидимы.** Кто включит `AdhocUseUdp`, у нас не появится ни в control, ни в
   релее — и с его стороны это будет выглядеть как «сервер не работает».
8. **Дубликаты DISCONNECT.** v2.0-клиент их не шлёт, но старые шлют; терпимость к DISCONNECT от
   не-участника группы убирать нельзя, иначе часть игроков получит `BUSY`.
