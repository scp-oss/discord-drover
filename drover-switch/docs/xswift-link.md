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
