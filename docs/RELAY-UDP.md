# UDP/ENet-транспорт релея (aemu_postoffice)

Спецификация второго транспорта: тот же `aemu_postoffice`, но поверх UDP + ENet. Документ
самодостаточен — по нему можно написать сервер с нуля, не открывая исходники ENet.

В PPSSPP есть настройка **`AdhocUseUdp`** (Настройки → Сеть), по умолчанию **выключена**:
выключена — клиент идёт по TCP (`RELAY.md`); включена — postoffice открывает ENet-соединение
на тот же порт **27313/UDP**, и TCP-релей такому клиенту не отвечает.

Сверено по `refs/aemu_postoffice` (`ed2dc78`: `client/postoffice.c`, `client/enet.c`,
`aemu_postoffice_packets.h`, `server_cpp/`, амальгама `ext/enet/enet.h` v2.7.0) и `refs/enet`
(upstream 1.3.18). Формат у амальгамы и upstream идентичен — сверено по `commandSizes[]`,
`ENetProtocol*`, константам MTU/таймаутов. `aemu_postoffice` — GPLv3
(https://github.com/Kethen/aemu_postoffice); ниже только короткие цитаты.
Каркас `src/AdHocServer/Net/Enet/` сверяйте с этим документом.

## 1. Модель сессий

**Одно ENet-соединение = одна postoffice-сессия** (не «одно на игрока»): отдельное соединение
на каждый `pdp_create` / `ptp_listen` / `ptp_connect` / `ptp_accept`.

```c
// postoffice.c: connect_wrapped
enet_handle[0] = connect_enet(addr4, addr6, 1, abort_connection, abort_connection_arg);
// enet.c
ENetHost *client = enet_host_create(NULL, 1, channels, 0, 0);   // peerCount=1, channels=1
ENetPeer *server = enet_host_connect(client, addr, channels, 0);
```

| Параметр | Значение | Следствие |
|---|---|---|
| `channels` | всегда `1` | единственный канал — **channelID 0** |
| `peerCount` | 1 | у клиента один peer, его индекс всегда `0` |
| bandwidth | 0 / 0 | «безлимит», отсюда `windowSize = 65536` |
| MTU | 1392 (`ENET_HOST_DEFAULT_MTU`) | клиент кладёт его в CONNECT |
| `data` в CONNECT / bind | 0 / `NULL` | у каждой сессии свой эфемерный UDP-порт |

У одного игрока живёт 5–10 соединений с **разных UDP-портов одного IP**: ключ пира —
(IP, UDP-порт), не IP. Пир между сессиями не переиспользуется (клиент делает
`enet_peer_disconnect` и выбрасывает host вместе с портом).

Первый пакет — **INIT, 24 байта, reliable, канал 0** (`create_and_init_socket` передаёт
`enet_reliable = true`). Байты те же, что по TCP: `int32 init_type | src[8] | u16 sport |
dst[8] | u16 dport`, little endian, `#pragma pack(1)`; `init_type`: 0 PDP, 1 PTP_LISTEN,
2 PTP_CONNECT, 3 PTP_ACCEPT, 4 PDP_UNRELIABLE. Порядок: CONNECT-событие ENet → INIT.
Сервер обязан принять INIT **сразу после отправки VERIFY_CONNECT**, не дожидаясь ACK.

## 2. Формат данных postoffice поверх ENet: идентичен TCP

**Ответ: да, байт в байт.** ENet здесь — поток байт, а не датаграммы: клиент склеивает
payload'ы ENet-пакетов и разбирает их теми же парсерами, что и TCP.

```c
// postoffice.c: один код, меняется только нижний слой
static int send_wrapped(int sock, void *enet_handle, bool enet_reliable, const char *buf, int len){
    if (enet_handle == NULL) return native_send(sock, buf, len);
    return send_enet(enet_handle, buf, len, 0, enet_reliable);   // канал 0, байты как есть
}
static int recv_wrapped(int sock, void *enet_handle, char *buf, int len){
    if (enet_handle == NULL) return native_recv(sock, buf, len);
    return recv_enet(enet_handle, buf, len, 0);
}
// enet.c: остаток пакета переносится в следующий вызов (packet_offset) — это поток
int packet_rem = packet->dataLength - ch->packet_offset;
int to_copy = buf_free > packet_rem ? packet_rem : buf_free;
memcpy(&buf[copied], &packet->data[ch->packet_offset], to_copy);
// enet.h: int recv_enet(...); // ... note that this wrapper operates in stream mode
```

Следствия: границы ENet-пакетов для postoffice **не значимы**. `pdp_send` = обычно один
ENet-пакет, `ptp_send` = **два** (`u32 size`, затем payload), большой блок — ещё и фрагменты.
Читая от клиента, сервер собирает поток и режет по postoffice-заголовкам. Эталон
(`pump_to_client` в `session.cpp`) шлёт **один блок на один ENet-пакет** — делайте так же.

```
PDP (в обе стороны):  dstMac[8] | u16 dport | u32 size | payload[size]
PTP_LISTEN  (сервер→клиент): srcMac[8] | u16 sport              (10 байт, уведомление)
PTP_CONNECT/ACCEPT (сервер→клиент): peerMac[8] | u16 peerPort    (10 байт, подтверждение)
PTP данные (в обе стороны): u32 size | payload[size]
```

Надёжность по типу сессии (`session.cpp`, поле `enet_reliable`):

| `init_type` | Клиент шлёт | Сервер отвечает |
|---|---|---|
| 0 PDP | `ENET_PACKET_FLAG_RELIABLE` → SEND_RELIABLE / SEND_FRAGMENT | reliable |
| 4 PDP_UNRELIABLE | `ENET_PACKET_FLAG_UNSEQUENCED` → SEND_UNSEQUENCED | **unsequenced** |
| 1 PTP_LISTEN / 2 PTP_CONNECT / 3 PTP_ACCEPT | reliable | reliable |

У `PDP_UNRELIABLE` пакеты теряются и переставляются, а парсер клиента потоковый — перестановка
двух PDP-кадров ломает разбор (эталон пишет «there be dragons»). Честный `SEND_UNSEQUENCED`
отправлять обязаны, но для игроков это «на свой риск».

## 3. ENet wire format

### 3.0 Порядок байт, заголовки пакета и команды

Все многобайтовые поля протокола пишутся через `ENET_HOST_TO_NET_16/32` = `htons/htonl`
(`ext/enet/enet.h:115`), то есть на x86/ARM это **сетевой порядок, big endian**. Payload
postoffice внутри — little endian. Структуры `ENET_PACKED`, выравнивания нет.

```
пакет:   +0 u16 peerID (BE): биты 15 SENT_TIME, 14 COMPRESSED, 13..12 sessionID, 11..0 peerIndex
         +2 u16 sentTime (BE): только если взведён SENT_TIME
команда: +0 u8 command: младшие 4 бита — номер (MASK 0x0F), 0x80 = FLAG_ACKNOWLEDGE,
                        0x40 = FLAG_UNSEQUENCED
         +1 u8 channelID: 0x00 — данные, 0xFF — системные (connect/verify/ping/disconnect)
         +2 u16 reliableSequenceNumber (BE)
```

`peerIndex` — индекс пира **в массиве получателя**: у клиента один peer, поэтому в пакетах
«клиент←» это всегда `0`, а от клиента приходит **наш** индекс. `0xFFF` = «пира нет»: с таким
заголовком ходит только CONNECT (и `disconnect_now`). `SENT_TIME` взводится, если в пакете есть
**хотя бы одна команда с флагом ACKNOWLEDGE**; пакет только из ACK'ов или unsequenced-данных
идёт с **2-байтовым** заголовком. `sentTime` = младшие 16 бит мс-счётчика отправителя.
`COMPRESSED` не нужен: клиент компрессор не включает. В одной датаграмме до 32 команд подряд —
разбор в цикле до конца буфера.

### 3.1 Команды и размеры (`commandSizes[]`)

| # | Команда | Байт | Клиент использует |
|---|---|---|---|
| 1 | ACKNOWLEDGE | 8 | да |
| 2 | CONNECT | 48 | да |
| 3 | VERIFY_CONNECT | 44 | шлёт только сервер |
| 4 | DISCONNECT | 8 | да |
| 5 | PING | 4 | да |
| 6 | SEND_RELIABLE | 6 | да |
| 7 | SEND_UNRELIABLE | 8 | нет |
| 8 | SEND_FRAGMENT | 24 | да |
| 9 | SEND_UNSEQUENCED | 8 | да |
| 10..12 | BANDWIDTH_LIMIT / THROTTLE_CONFIGURE / SEND_UNRELIABLE_FRAGMENT | 12/16/24 | нет |

Сверх размера идёт payload (6/7/8/9/12). Неизвестный номер (`>= 13`) или команда, не влезающая
в буфер, — обрезать разбор и выбросить остаток датаграммы (`break` в ENet), пир не рвать.

### 3.2 CONNECT (клиент → сервер), 48 байт

```
+0   u8  command = 0x82            (2 | FLAG_ACKNOWLEDGE)
+1   u8  channelID = 0xFF
+2   u16 reliableSequenceNumber = 1
+4   u16 outgoingPeerID     = 0    (индекс пира в host'е клиента)
+6   u8  incomingSessionID  = 0xFF (первый коннект)
+7   u8  outgoingSessionID  = 0xFF
+8   u32 mtu                = 1392
+12  u32 windowSize         = 65536
+16  u32 channelCount       = 1
+20  u32 incomingBandwidth  = 0
+24  u32 outgoingBandwidth  = 0
+28  u32 packetThrottleInterval     = 5000
+32  u32 packetThrottleAcceleration = 2
+36  u32 packetThrottleDeceleration = 2
+40  u32 connectID  = случайный 32-битный, новый на каждый коннект
+44  u32 data       = 0
```

Заголовок пакета: `peerID = 0x8FFF` (0xFFF | SENT_TIME), затем `sentTime`.

Приём (как `enet_protocol_handle_connect`): `channelCount` вне 1..255 → выбросить, иначе прижать
к своему лимиту (хватает 1); занять свободный слот; `peer.mtu = min(1392, mtu&576..4096)`;
сессии — строго по формуле ENet, иначе клиент выбросит наши пакеты как «чужие»:

```
incoming = (connect.incomingSessionID == 0xFF ? peer.outgoingSessionID
                                              : connect.incomingSessionID);
incoming = (incoming + 1) & 3;
if (incoming == peer.outgoingSessionID) incoming = (incoming + 1) & 3;
peer.outgoingSessionID = incoming;      // наши session-биты в заголовке

outgoing = (connect.outgoingSessionID == 0xFF ? peer.incomingSessionID
                                              : connect.outgoingSessionID);
outgoing = (outgoing + 1) & 3;
if (outgoing == peer.incomingSessionID) outgoing = (outgoing + 1) & 3;
peer.incomingSessionID = outgoing;      // что обязаны видеть от клиента
```

Для свежего пира (`0xFF`/`0xFF`) обе величины = `0`, при переиспользовании слота — инкремент.
`peer.outgoingPeerID = connect.outgoingPeerID` (у клиента `0`) — это поле мы пишем в заголовок
своих пакетов. `connectID` и три throttle-числа запомнить: их надо вернуть как есть.

### 3.3 VERIFY_CONNECT (сервер → клиент), 44 байта

```
+0   u8  command = 0x83            (3 | FLAG_ACKNOWLEDGE)
+1   u8  channelID = 0xFF
+2   u16 reliableSequenceNumber = 1
+4   u16 outgoingPeerID = <наш индекс пира>
+6   u8  incomingSessionID = incoming
+7   u8  outgoingSessionID = outgoing
+8   u32 mtu                = 1392 (лучше ровно то, что прислал клиент)
+12  u32 windowSize         = 65536
+16  u32 channelCount       = 1
+20  u32 incomingBandwidth  = 0
+24  u32 outgoingBandwidth  = 0
+28  u32 packetThrottleInterval     = <эхо из CONNECT>
+32  u32 packetThrottleAcceleration = <эхо из CONNECT>
+36  u32 packetThrottleDeceleration = <эхо из CONNECT>
+40  u32 connectID                  = <эхо из CONNECT>
```

Заголовок: `peerIndex | SENT_TIME | (outgoingSessionID << 12)`, BE. Клиент валидирует жёстко
(`enet_protocol_handle_verify_connect`):

```c
if (channelCount < 1 || channelCount > 255 ||
    packetThrottleInterval     != peer->packetThrottleInterval ||
    packetThrottleAcceleration != peer->packetThrottleAcceleration ||
    packetThrottleDeceleration != peer->packetThrottleDeceleration ||
    connectID != peer->connectID)
{ enet_protocol_dispatch_state(host, peer, ENET_PEER_STATE_ZOMBIE); return -1; }
```

`connectID` и три throttle обязаны быть побайтово равны полям CONNECT, иначе клиент молча
отвалится. «Соединение установлено» у клиента = разобран VERIFY_CONNECT (`notify_connect` →
`ENET_EVENT_TYPE_CONNECT` → `connection->connected = true`, `connect_enet` выходит из ожидания),
ACK для этого не нужен. Серверу для своего CONNECTED нужен ACK на VERIFY (состояние
`ACKNOWLEDGING_CONNECT` требует `commandNumber == VERIFY_CONNECT`), но **данные принимать можно
сразу** после отправки VERIFY.

### 3.4 ACKNOWLEDGE, 8 байт

```
+0  u8  command = 0x01
+1  u8  channelID  : копия channelID подтверждаемой команды (0x00 данные, 0xFF системные)
+2  u16 reliableSequenceNumber : копия номера подтверждаемой команды
+4  u16 receivedReliableSequenceNumber : тот же номер ещё раз
+6  u16 receivedSentTime : sentTime из заголовка пакета, где пришла команда
```

ACK снимает **ровно одну** команду с совпавшими `(channelID, reliableSequenceNumber)`
(`remove_sent_reliable_command`) — кумулятивности нет. ACK'аем **каждую** команду с флагом
ACKNOWLEDGE: CONNECT, VERIFY_CONNECT, PING, SEND_RELIABLE, SEND_FRAGMENT, DISCONNECT с флагом.
`receivedSentTime` влияет только на RTT у клиента. «Доставлено» у клиента = команда снята из
`sentReliableCommands` по ACK, иначе ретрансмит с удвоением RTO (§4). **Не пропускать номера**:
клиент отдаёт наверх только непрерывный префикс по каналу, «дырка» = вечная блокировка.

### 3.5 SEND_RELIABLE и SEND_UNSEQUENCED

```
SEND_RELIABLE (6 + payload):       SEND_UNSEQUENCED (8 + payload):
+0  u8  command = 0x86  (6 | ACK)  +0  u8  command = 0x49  (9 | UNSEQUENCED)
+1  u8  channelID = 0              +1  u8  channelID = 0
+2  u16 reliableSequenceNumber     +2  u16 reliableSequenceNumber = 0
      (по каналу 1, 2, 3..., 0 не используется)
+4  u16 dataLength                 +4  u16 unsequencedGroup (+1 на пакет, общий на пира)
+6  payload[dataLength]            +6  u16 dataLength
                                   +8  payload[dataLength]
```

Максимум payload без фрагментации — **1364** = `mtu - 4 - 24` при MTU 1392 (порог в
`enet_peer_send` считается по размеру SEND_FRAGMENT, а не SEND_RELIABLE); в unsequenced
теоретический предел 1380, практический тот же. Дубли unsequenced отбрасываются по окну
`unsequencedGroup % 1024` (64 окна по 1024). Если unsequenced-пакет больше 1364, ENet режет его
**reliable** SEND_FRAGMENT (`SEND_UNRELIABLE_FRAGMENT` требует флага
`ENET_PACKET_FLAG_UNRELIABLE_FRAGMENT`, которого клиент не ставит) — большой
`PDP_UNRELIABLE`-кадр едет надёжными фрагментами.

### 3.6 SEND_FRAGMENT, 24 байта + payload

```
+0  u8  command = 0x88   (8 | FLAG_ACKNOWLEDGE)
+1  u8  channelID = 0
+2  u16 reliableSequenceNumber : номер ЭТОГО фрагмента (сквозной по каналу)
+4  u16 startSequenceNumber : номер первого фрагмента блока (= seq фрагмента 0)
+6  u16 dataLength
+8  u32 fragmentCount
+12 u32 fragmentNumber  : 0..fragmentCount-1
+16 u32 totalLength     : длина блока целиком
+20 u32 fragmentOffset  : смещение фрагмента в блоке
+24 payload[dataLength]
```

`fragmentCount = ceil(totalLength / 1364)`; `fragmentLength = mtu - 4 - 24`. Все фрагменты блока
имеют один `startSequenceNumber` и идут подряд `start..start+count-1`. Блок собран, когда
получены все фрагменты: наверх выдаётся **один** пакет длиной `totalLength`, а
`incomingReliableSequenceNumber += fragmentCount - 1`. Каждый фрагмент ACK'ается отдельно своим
`reliableSequenceNumber`; дубли отбрасываются битовой маской, порядок внутри блока не важен.
Проверки: `fragmentCount <= 1<<20`, `fragmentNumber < fragmentCount`, `totalLength <= 32 МиБ`,
`totalLength >= fragmentCount`, `fragmentOffset < totalLength`,
`fragmentLength <= totalLength - fragmentOffset`, иначе выбросить блок. На практике:
PDP ≤ 10254 → 8 фрагментов, PTP ≤ 50 КиБ + 4 → 38; держите предел на число одновременно
собираемых блоков (антифлуд).

### 3.7 PING и DISCONNECT

```
PING (4):                          DISCONNECT (8):
+0  u8  command = 0x85 (5 | ACK)   +0  u8  command = 0x84 (4 | ACK)  — штатное закрытие, ждёт ACK
+1  u8  channelID = 0xFF           |             = 0x44 (4 | UNSEQUENCED) — disconnect_now, без ACK
+2  u16 reliableSequenceNumber     +1  u8  channelID = 0xFF
     (peer-уровневый счётчик 0xFF) +2  u16 reliableSequenceNumber
                                   +4  u32 data = 0
```

Клиент пингует каждые 500 мс простоя, если нет неподтверждённых надёжных команд; ACK с тем же
номером и channelID 0xFF обязателен, иначе через ~5 с сессия умрёт. `enet_peer_disconnect` →
`0x84`, `close_now_enet` → `0x44`. На `0x84` — ACK, затем уничтожить пир и его postoffice-сессию;
на `0x44` — сразу. Закрывая сессию по простою сами, шлём `0x84`, ждём ACK несколько RTO, ресурсы
освобождаем в любом случае.

## 4. Таймауты и ретраи (дефолты ENet — их надо соблюсти)

| Параметр | Значение | Источник |
|---|---|---|
| Начальный RTT / RTT variance | 500 / 0 мс | `ENET_PEER_DEFAULT_ROUND_TRIP_TIME` |
| RTO первой передачи | `RTT + 4*RTTvar` = 500 мс | `check_outgoing_commands` |
| Удвоение RTO | `RTO *= 2` на каждый ретрансмит | `check_timeouts` |
| `timeoutLimit` | 32 (`2^(attempts-1) >= 32`) | `ENET_PEER_TIMEOUT_LIMIT` |
| `timeoutMinimum` / `timeoutMaximum` | 5000 / 30000 мс | `ENET_PEER_TIMEOUT_MIN/MAXIMUM` |
| `pingInterval` | 500 мс | `ENET_PEER_PING_INTERVAL` |
| Ожидание коннекта у клиента | **5000 мс, жёстко** | `connect_enet` (`time_spent_ms >= 5000`) |
| MTU / `windowSize` | 1392 / 65536 | `ENET_HOST_DEFAULT_MTU`, `MAXIMUM_WINDOW_SIZE` |
| `maximumPacketSize` / `duplicatePeers` | 32 МиБ / 0xFFF | `host.c` |

Дисконнект (`enet_protocol_check_timeouts`): `(now - earliestTimeout) >= 30000` **ИЛИ**
(`2^(sendAttempts-1) >= 32` **И** `(now - earliestTimeout) >= 5000`). При полной потере пакетов
клиент отваливается через **5–6 с** после первой неудачи — раньше 30-секундного предела.

Практика: на CONNECT отвечать мгновенно (весь бюджет клиента — 5 с, и внутри него ещё установка
соединения); VERIFY_CONNECT ретранслировать по повторному CONNECT с тем же `connectID`; свои
reliable-команды ретранслировать с RTO 500 мс и удвоением, прекращая после ~30 с или 6 попыток.
Пир убивать по простою щедро: клиент пингует каждые 500 мс, но при паузе эмулятора `pump_enet`
не вызывается вовсе — разумно 60 с тишины плюс жёсткий `lifetime`, как в TCP-релее.

## 5. Чек-лист серверной реализации

1. **Один UDP-сокет** на 27313 (тот же номер, что TCP), bind `0.0.0.0`; он обслуживает **всех**
   игроков, как эталон `enet_host_create(addr, max_num_sessions, 1, 0, 0)`.
2. **Таблица пиров**: слоты 0..N-1, индекс слота = peer ID; поиск по (IP, UDP-порт) **и**
   проверка peer ID из заголовка; пир с другого адреса — выбросить.
3. **Разбор датаграммы**: заголовок (2 или 4 байта по SENT_TIME) → цикл команд; пир по
   `peerID`, `0xFFF` = «не соединён» (разрешён только CONNECT).
4. **CONNECT** → создать пир, учесть лимиты сессий, отправить VERIFY_CONNECT (§3.3) в ретрансмит.
5. **ACK** → снять команду из очереди ретрансмита (таймер по самому старому пакету, RTO 500 мс
   ×2); для VERIFY_CONNECT (channelID 0xFF, seq 1) — перевести пир в CONNECTED.
6. **SEND_RELIABLE** → ACK + payload вверх; **SEND_FRAGMENT** → ACK каждого фрагмента, сборка
   блока по `startSequenceNumber`, выдать блок целиком; **SEND_UNSEQUENCED** → без ACK.
7. **Вверх** — тот же парсер postoffice, что у TCP-релея (INIT 24, PDP-кадры, PTP-блоки);
   на каждый пир свой буфер потока и своя postoffice-сессия.
8. **Вниз** — один блок = один ENet-пакет канала 0: ≤1364 → SEND_RELIABLE, больше →
   SEND_FRAGMENT по 1364; для `init_type == 4` — SEND_UNSEQUENCED. Номера строго по порядку.
9. **Flow control**: не больше `windowSize` (65536) неподтверждённых надёжных байт на пира,
   иначе получатель начнёт резать по окнам `reliableWindows` (16 окон по 4096 номеров).
10. **PING** → ACK с тем же seq и channelID 0xFF; **DISCONNECT** → ACK (для `0x84`) + освободить пир.
11. **Таймаут и освобождение**: 60 с тишины или исчерпаны ретрансмиты → снять postoffice-сессию
    из таблицы, выбросить очереди ретрансмита и сборки, обнулить слот (sessionID следующего
    коннекта — по §3.2).
12. **Мусор** (неизвестный peer ID, датаграмма < 2 байт, неизвестная команда,
    `channelID >= channelCount` у data-команд) — молча выбросить, считать только счётчики.
13. **IPv6**: клиент умеет v6; если сервер слушает только IPv4, а имя adhoc-сервера резолвится
    в IPv6, коннект отвалится через 5 с — распознать по логу (лучше слушать dual-stack).

## 6. Подводные камни

1. **Big endian в конверте, little endian в payload.** `peerID`, `sentTime`,
   `reliableSequenceNumber`, `mtu`, `connectID` — сетевой порядок. Самая частая ошибка порта.
2. **peerID — индекс получателя, не отправителя.** Клиенту пишем `0`, от клиента принимаем
   **свой** индекс; до VERIFY_CONNECT у клиента в заголовке `0xFFF`.
3. **connectID и throttle в VERIFY_CONNECT** должны точно совпадать с CONNECT, иначе клиент
   молча уходит в ZOMBIE (легко испортить знаковостью при конвертации).
4. **Session-биты (13..12).** Ошибка → пакет выбрасывается как чужой
   (`sessionID != peer->incomingSessionID`). Считать строго по §3.2.
5. **Дубли CONNECT.** Если VERIFY/ACK потерялся, клиент ретранслит CONNECT с тем же `connectID`;
   ENet такой пакет выбрасывает и ACK не шлёт. Правильно для нас — **повторно отправить
   VERIFY_CONNECT**: клиент дубль переживает (`handle_verify_connect` при `state != CONNECTING`
   игнорирует команду, но ACK ставит). Иначе клиент застрянет до 5-секундного таймаута.
6. **Пропуск в reliable-номерах = вечная блокировка** получателя; лечится только ретрансмитом.
7. **ACK не кумулятивный**: нужен ACK на каждую команду и ровно с её `(channelID, seq)`.
8. **SENT_TIME обязателен**, если в пакете есть команда с ACKNOWLEDGE: иначе ENet прекращает
   разбор остатка пакета (`if (!(flags & SENT_TIME)) break;`).
9. **MTU**: датаграмма ≤ 1392, фрагмент ≤ 1364. Кривой MTU в VERIFY не смертелен, но меняет
   нарезку у клиента — лучше эхо 1392.
10. **Потери и порядок** восстанавливают только reliable-механизмы; у `PDP_UNRELIABLE` порядок
    не гарантирован by design.
11. **Неизвестная команда** — `break` разбора, пир не закрывать (новая версия клиента не должна
    убивать сессию). Но неизвестный `peerID` — выбрасывать датаграмму целиком.
12. **`dataLength` из сети — недоверенное число**: проверять `offset + len <= размер датаграммы`,
    иначе выход за буфер (в C# — исключение в потоке приёма).
13. **Один игрок = много пиров**: не привязывать пир к IP, у одного IP их 5–10 с разными портами.
14. **Порты.** 27313/TCP и 27313/UDP не конфликтуют; UDP-проба из `RELAY.md` (`udpProbe`)
    должна быть выключена/переосмыслена, когда UDP станет настоящим транспортом.

## 7. Как это проверить

1. **Собрать клиент aemu_postoffice и прогнать тесты** — самый честный вариант:
   `refs/aemu_postoffice/client/test.c`, `main()` уже вызывает `test_pdp(true, true)`,
   `test_pdp(true, false)`, `test_ptp(true)` (reliable PDP, unreliable PDP, PTP). Сборка:
   `client/build_windows.sh` (mingw) либо теми же файлами вручную (`postoffice.c`, `enet.c`,
   `sock_impl_windows.c`, `list.c`, `log_impl_stdc.c`, `postoffice_mem_stdc.c`,
   `mutex_impl_cpp.cpp`, `delay_impl_cpp.cpp`); адрес сервера в тесте — константа.
2. **PPSSPP с `AdhocUseUdp = Yes`**: в логе сервера появляются CONNECT и INIT с `init_type`
   0/1/2/3/4. `tools/adhoc_session.py` из PPSSPP гоняет postoffice по **TCP** — проверяет
   общий парсер, но не ENet.
3. **Wireshark** `udp.port == 27313`: у CONNECT первые два байта `8F FF` (peerID 0xFFF |
   SENT_TIME), далее `82` (CONNECT|ACK), `FF` (channelID), `00 01` (seq = 1) — расхождение
   означает ошибку порядка байт.
4. **Негативные проверки**: подменить `connectID` в VERIFY (клиент должен отвалиться); потерять
   30 % пакетов (`clumsy`/`tc`) — сессия должна выживать до 5–6 с тишины; прислать мусорные
   датаграммы — сервер не должен падать.
