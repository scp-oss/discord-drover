# X Swift ↔ DroverSwitch: «Синк с Drover» (протокол v1)

Локальный JSON-API на мосту DroverSwitch: `http://127.0.0.1:<порт>/xswift/api/*`, порт 31128…31137
(первый свободный, `BridgePort`). Слушает только 127.0.0.1.

## Защита
- Запрос принимается, только если `Origin` = `chrome-extension://<id>` или `moz-extension://<uuid>`
  и есть заголовок `X-XSwift-Api: 1`. Страница сайта не может добавить свой заголовок без CORS-preflight
  (мост на него не отвечает), а без CORS-заголовков не может прочитать ответ.
- Первое подключение — окно «Разрешить?» в DroverSwitch. После «Да» расширение получает токен
  (64 hex), в settings.json хранится только SHA-256 токена и Origin. Дальше — заголовок `X-XSwift-Token`.
- Отказ — пауза 30 с (429); пока окно открыто, второй запрос — 409.

## Вызовы
Все вызовы — POST с JSON-телом: у GET Chrome не шлёт Origin расширения.
| Вызов | Токен | Ответ |
|---|---|---|
| `POST /xswift/api/status` (или GET) | нет | `{app:"DroverSwitch", version, api:1, paired, bridge:"http://127.0.0.1:P", active?, profiles?}` (`active`/`profiles` — только с токеном) |
| `POST /xswift/api/pair` `{client}` | нет | окно в DroverSwitch → `{token}` или 403 |
| `POST /xswift/api/proxy` `{label, url}` | да | профиль добавлен или обновлён (тот же host:port): `{ok, name, updated}` |
| `POST /xswift/api/pull` `{}` | да | прокси, отправленные кнопкой «Передать прокси» (без страницы в браузере): `{seq, proxies:[{label, token:"iv:data", active}]}`, ключ — sha256hex(токен подключения)[:32]; каждая отправка отдаётся одному X Swift один раз, держится 10 мин; нечего — `{proxies:[]}` |
| `POST /xswift/api/unpair` | да | `{ok}` |

`url` — `http://[login:password@]host:port` или `socks5://host:port` (как в drover.ini).

## Что делает X Swift
- **Использовать выход Drover** — добавляет прокси `http://127.0.0.1:P` «DroverSwitch» без пароля:
  браузер идёт через активный профиль Drover и переключается вместе с ним.
- **Отправить в Drover** — выбранный прокси уходит в DroverSwitch профилем (с логином и паролем).
- Drover не отвечает → «Скачать DroverSwitch» (последний релиз `drover-switch-v*` с GitHub).

## «Передать прокси» без браузера (0.2.42 / X Swift 1.8.20)
Если X Swift подключён, кнопка «Передать прокси» в DroverSwitch не открывает страницу: прокси ставятся в очередь,
X Swift забирает их вызовом pull раз в 30 с (chrome.alarms) и при открытии своего попапа. Версия из Drover главнее —
профиль X Swift с тем же host:port или тем же именем перезаписывается. Shift+«Передать прокси» — старый способ, через страницу.

## Native Messaging (DroverSwitch 0.2.43+, X Swift 1.8.22+)

Основной канал. Кнопка «Подключить» и окно «Разрешить» не нужны: браузер сам проверяет, какое расширение подключается.

```
X Swift (MV3) ──connectNative('com.droverswitch.host')──► DroverSwitch.exe в режиме хоста (stdio, без окна и трея)
                                                            │ POST http://127.0.0.1:<мост>/xswift/api/nm
                                                            │ X-Drover-Nm: <токен этого запуска>, X-Drover-Origin: <расширение>
                                                            ▼
                                                     DroverSwitch (трей)
```

- **Регистрация.** При каждом запуске DroverSwitch пишет манифесты хоста в `%APPDATA%\DroverSwitch\native-messaging\`. Ключи `HKCU\Software\<браузер>\NativeMessagingHosts\com.droverswitch.host` прописываются для Chrome, Chrome for Testing, Chromium, Edge, Яндекса, Brave и Firefox. Ключ Chrome читают также Opera и Vivaldi. Хост — тот же `DroverSwitch.exe`: `Program.Main` узнаёт по аргументам, что его запустил браузер (`chrome-extension://…/` или `<манифест>.json x-swift@xswift.ext`), и не загружает WPF.
- **Кого пускает браузер.**
  - Chrome и другие Chromium-браузеры: X Swift из Chrome Web Store (`iimmpokfjcfhckdcnplpfklmfmebpfcf`) и все `chrome-extension://id`, которые подключали кнопкой. Так работают сборки не из магазина: один раз «Подключить», дальше без него.
  - Firefox и Zen: `x-swift@xswift.ext`.
- **nm.json** (`%APPDATA%\DroverSwitch\nm.json`) содержит `{port, token, pid, version}`. Файл пишется после старта моста и удаляется при выходе. Токен случайный, новый при каждом запуске. Хост читает файл при каждом запросе.
- **Сообщения расширения:** `{id, type, …}`. Ответ — тот же `id` и `ok`.

  | type | Что делает |
  |---|---|
  | `hostPing` | Отвечает сам хост: `{ok, host}`. |
  | `status` | `{ok, app, version, api, paired:true, via:"nm", bridge, active, profiles}`. |
  | `subscribe` | Хост держит у DroverSwitch долгий запрос `wait` (до 25 с) и сразу присылает расширению `{type:"offer", seq, proxies:[{label,url,active}]}`, когда нажали «Передать прокси». |
  | `ack` | `{seq, count}`: X Swift принял отправку. DroverSwitch показывает «X Swift принял прокси (N)». |
  | `proxy` | `{label, url}`: добавить или обновить профиль в DroverSwitch (`http://` или `socks5://`). |
  | `launch` | Запустить DroverSwitch, если он не запущен, через `explorer.exe`, вне задания браузера. Хост ждёт до 35 с. |

  Хост сам присылает `{type:"gone"}` и завершается, когда DroverSwitch закрылся.
- **X Swift** держит порт открытым, пока DroverSwitch запущен; заодно не засыпает service worker. Пока DroverSwitch не запущен, X Swift не запускает хост: раз в 30 с проверяет мост обычным запросом `status`. Если хоста нет (DroverSwitch старше 0.2.43), X Swift пробует снова через 30 минут, а работает прежний путь через `127.0.0.1` с подключением кнопкой.
- **«Передать прокси»** без страницы срабатывает, если X Swift на связи по Native Messaging или подключён кнопкой. При Native Messaging прокси приходят за 1–2 секунды.

### Автосинхронизация и постоянный ID (DroverSwitch 0.2.44+, X Swift 1.8.23+)

- **Постоянный ID сборок не из магазина.** В `XSwift/manifest.json` вписан `key` — открытая часть ключа разработчика (`xswift/tools/devkey/public-key.txt`, закрытая — только у сборщика). Поэтому у распакованной копии X Swift (Disk X, GitHub) всегда ID `fjbnehiohphbolnpbllejjhmhjmjlpmk`, и DroverSwitch пускает его без «Подключить». В пакет для Chrome Web Store `key` не попадает (`build.sh`), у магазинной версии свой ID `iimmpokfjcfhckdcnplpfklmfmebpfcf`.
  - Если распакованная копия раньше стояла без `key`, после обновления у неё будет другой ID. Для Chrome это новое расширение, настройки старого не переносятся: сделать экспорт настроек до обновления и импорт после.
- **Автосинхронизация** включена по умолчанию; в X Swift её выключает переключатель «🔄 Sync proxies from DroverSwitch automatically» в блоке DroverSwitch.
  - `subscribe {autoSync}`. Хост ждёт `wait {after, autoSync, haveRev}`. Если «версия» списка профилей DroverSwitch (`rev` — SHA-256 имён и адресов) отличается от принятой этим расширением (`settings.json` → `XSwiftSynced[origin]`), приходит `offer {auto:true, rev, proxies}` — весь список.
  - X Swift добавляет и обновляет прокси (по host:port или имени), ничего не удаляет. В ответ отправляет `ack {rev, count}`, где `count` — сколько прокси реально изменилось.
  - Каждое сохранение настроек DroverSwitch будит ждущий `wait` (`XSwiftLink.Poke`). Изменения доходят до X Swift за 1–2 секунды.
  - DroverSwitch показывает «X Swift получил прокси из DroverSwitch (N)», только если N > 0. В блоке X Swift выводится «подключён · синхр. ЧЧ:ММ».
- **Подключение.** X Swift подключается через 3 с после старта браузера, при неудаче повторяет через 12 с, дальше — проверкой раз в 30 с. Если хоста не было (DroverSwitch до 0.2.43), X Swift подключается на ближайшей проверке, как только мост отвечает версией 0.2.43+, без 30-минутной паузы.
