# ZapretUI · Сторонние компоненты

[MIT](LICENSE) распространяется на собственный код ZapretUI от 1wyler1 Сторонние компоненты, их названия, значки и товарные знаки сохраняют свои условия использования. Авторские уведомления и тексты лицензий собраны в [THIRD_PARTY_LICENSES.txt](THIRD_PARTY_LICENSES.txt). Названия разделов ниже соответствуют разделам этого файла.

## Движок и правила

- **Zapret2** · bol-van, MIT. [Базовый код 1.0.7](https://github.com/bol-van/zapret2/tree/038c97e5819df10f8e8c22a2f1fffe57f2f7379b). Используются движок winws2 и Lua-скрипты. В сборке ZapretUI изменены проверка списков, режим диагностики и обработка соединений. Изменения ZapretUI не являются официальным выпуском bol-van.
- **Flowseal** · Flowseal и bol-van, MIT. [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) послужил основой для настройки стратегий и списков. Уведомление Flowseal приводится в исходном виде и описывает состав проекта Flowseal.
- **LuaJIT** · Mike Pall, Yichun Zhang и OpenResty Inc., MIT. [Исходники OpenResty LuaJIT](https://github.com/openresty/luajit2/tree/dcc9c9ee67e1a5d3d636bd7745e95ddb4a1c70bc). Дополнительные уведомления приведены в тексте лицензии.
- **zlib** · Jean-loup Gailly и Mark Adler, [лицензия zlib](https://zlib.net/zlib_license.html).
- **Встроенные библиотеки движка** · kavl (Attractive Chaos, MIT), uthash (Troy D. Hanson, BSD-1-Clause), код RFC 6234 (IETF Trust и авторы, условия BSD), AES и GCM (Steven M. Gibson, public domain). Включены уведомления из [заголовков движка](https://github.com/bol-van/zapret2/tree/038c97e5819df10f8e8c22a2f1fffe57f2f7379b/nfq2), в том числе для сетевых заголовков GNU и Berkeley.

## Системные компоненты и исходный код

- **ProxyBridge для Windows** · Anof-cyber/InterceptSuite, MIT. В [фильтре приложений](AppRouterSource/) адаптирован код передачи данных через IOCP и подход к маршрутизации соединений из [исходного проекта](https://github.com/InterceptSuite/ProxyBridge/tree/27e192086903b92b625e23b82b52b3791b26968a/Windows/src). Подробности в [уведомлении](AppRouterSource/NOTICE.md).

- **WinDivert** · basil00 и участники WinDivert. Для распространения выбрана LGPL-3.0. [Исходники 2.2.2](https://github.com/basil00/WinDivert/tree/v2.2.2) · [архив исходников](https://github.com/basil00/WinDivert/archive/refs/tags/v2.2.2.zip) · [официальная сборка](https://github.com/basil00/WinDivert/releases/tag/v2.2.2). Драйвер WinDivert64.sys совпадает с версией x64 из WinDivert-2.2.2-A. В поставляемой WinDivert.dll относительно этой сборки изменены только поля DllCharacteristics (установлен DYNAMIC_BASE) и CheckSum заголовка PE. Исходный код библиотеки для этих изменений менять не требуется.
- **Cygwin** · Red Hat и участники Cygwin. Библиотека cygwin1.dll 3.4.10 распространяется по LGPL-3.0-or-later с [исключением для независимых модулей](https://cygwin.com/licensing.html). [Исходный код и инструкции сборки](https://github.com/cygwin/cygwin/tree/cygwin-3.4.10) · [архив исходников](https://github.com/cygwin/cygwin/archive/refs/tags/cygwin-3.4.10.tar.gz). Уведомления Newlib приложены отдельно в общем файле лицензий.
- **Xray-core** · XTLS и участники проекта, MPL-2.0. В комплекте используется неизменённый xray.exe v26.11.9. [Исходный код](https://github.com/XTLS/Xray-core/tree/v26.11.9) · [архив исходников](https://github.com/XTLS/Xray-core/archive/refs/tags/v26.11.9.zip). Копия лицензии также находится в core/ai/LICENSE.txt.
- **Wintun** 0.14.1 x64 · WireGuard LLC. Неизменённая библиотека виртуального адаптера. [Сайт](https://www.wintun.net/) · [лицензия для готовых бинарных файлов](ZapretUI/core/ai/LICENSE-Wintun.txt).
- **.NET и Windows Desktop** · .NET Foundation и участники, MIT. [Среда выполнения](https://github.com/dotnet/runtime), [WPF](https://github.com/dotnet/wpf) и [Windows Forms](https://github.com/dotnet/winforms). Включены уведомления среды выполнения .NET 8 для Windows x64.

## Оформление

- **Twemoji 17.0.2** · Twitter, Inc. и другие участники [Twemoji](https://github.com/jdecked/twemoji). Неизменённые рисунки эмодзи и флагов используются на условиях [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).
- **Lobe Icons 2.13.0** · LobeHub, [MIT](https://github.com/lobehub/lobe-icons). Используются значки сервисов. Права на товарные знаки принадлежат их владельцам.

Разделы с исходниками относятся к перечисленным сторонним компонентам. Публикация этих уведомлений не означает, что авторы компонентов поддерживают ZapretUI.

## English · Third-party notices

- **ProxyBridge for Windows** · Anof-cyber/InterceptSuite, MIT. The [app routing helper](AppRouterSource/) adapts IOCP relay code and connection routing techniques from [ProxyBridge](https://github.com/InterceptSuite/ProxyBridge/tree/27e192086903b92b625e23b82b52b3791b26968a/Windows/src). See [notice](AppRouterSource/NOTICE.md).

The [MIT license](LICENSE) covers original ZapretUI code by 1wyler1 Third-party components retain their own terms. See [full notices and license texts](THIRD_PARTY_LICENSES.txt). Names and trademarks belong to their owners.

- **Zapret2** by bol-van, MIT. Based on [1.0.7](https://github.com/bol-van/zapret2/tree/038c97e5819df10f8e8c22a2f1fffe57f2f7379b). ZapretUI uses Lua scripts and a modified winws2 with changes to list checks, diagnostics and connection handling.
- **Flowseal** by Flowseal and bol-van, MIT. [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) informed strategy and list configuration. The original Flowseal notice describes its own distribution.
- **LuaJIT** by Mike Pall, Yichun Zhang and OpenResty Inc., MIT. [Source](https://github.com/openresty/luajit2/tree/dcc9c9ee67e1a5d3d636bd7745e95ddb4a1c70bc). **zlib** by Jean-loup Gailly and Mark Adler, zlib license.
- **Engine dependencies** include kavl by Attractive Chaos (MIT), uthash by Troy D. Hanson (BSD-1-Clause), RFC 6234 code by IETF Trust and contributors (BSD terms), AES and GCM by Steven M. Gibson (public domain) and GNU and Berkeley networking headers.
- **WinDivert** by basil00 and contributors, distributed under LGPL-3.0. [Source archive](https://github.com/basil00/WinDivert/archive/refs/tags/v2.2.2.zip). The x64 driver matches WinDivert-2.2.2-A. Only the DLL’s PE DllCharacteristics (DYNAMIC_BASE enabled) and CheckSum fields differ from that release.
- **Cygwin** by Red Hat and contributors, LGPL-3.0-or-later with the [independent module exception](https://cygwin.com/licensing.html). [3.4.10 source archive](https://github.com/cygwin/cygwin/archive/refs/tags/cygwin-3.4.10.tar.gz). Newlib notices are included.
- **Xray-core** by XTLS and contributors, MPL-2.0. Unmodified v26.11.9. [Source archive](https://github.com/XTLS/Xray-core/archive/refs/tags/v26.11.9.zip).
- **Wintun** 0.14.1 x64 by WireGuard LLC. Unmodified virtual adapter library. [Website](https://www.wintun.net/) · [Prebuilt Binaries License](ZapretUI/core/ai/LICENSE-Wintun.txt).
- **.NET and Windows Desktop** by .NET Foundation and contributors, MIT. Runtime notices are included.
- **Twemoji 17.0.2** by Twitter, Inc. and [contributors](https://github.com/jdecked/twemoji), unmodified emoji artwork under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). **Lobe Icons 2.13.0** by [LobeHub](https://github.com/lobehub/lobe-icons), MIT.

These notices do not imply endorsement of ZapretUI.

