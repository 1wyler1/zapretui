![ZapretUI — подбор стратегий для вашей сети](zui-cover.svg)

<p align="center">
  <a href="https://github.com/1wyler1/zapretui/releases/latest/download/ZapretUI-Setup.exe"><img src="zui-download.svg" width="320" alt="Скачать ZapretUI для Windows x64"></a>
</p>

<p align="center">
  <a href="https://github.com/1wyler1/zapretui/releases/latest"><img alt="Последняя версия" src="https://img.shields.io/github/v/release/1wyler1/zapretui?label=%D0%B2%D0%B5%D1%80%D1%81%D0%B8%D1%8F&amp;color=ff9377&amp;labelColor=35242b"></a>
  <a href="https://github.com/1wyler1/zapretui/releases"><img alt="Скачивания файлов релизов" src="https://img.shields.io/github/downloads/1wyler1/zapretui/total?label=%D1%81%D0%BA%D0%B0%D1%87%D0%B8%D0%B2%D0%B0%D0%BD%D0%B8%D0%B9%20%D1%84%D0%B0%D0%B9%D0%BB%D0%BE%D0%B2&amp;color=ff9377&amp;labelColor=35242b"></a>
</p>

**ZapretUI** — приложение для Windows x64, которое помогает открывать YouTube, Discord и другие сервисы при ограничениях в вашей сети. Если для YouTube лучше работает одна стратегия, а для Discord другая, **Adaptive** объединит их в одном профиле. Переключать настройки вручную не придётся.

[Сайт проекта](https://1wyler1.github.io/zapretui/) · [Скачать установщик](https://github.com/1wyler1/zapretui/releases/latest/download/ZapretUI-Setup.exe) · [Что нового и SHA-256](https://github.com/1wyler1/zapretui/releases/latest) · [Все версии](https://github.com/1wyler1/zapretui/releases)

## Первый запуск

1. Скачайте **ZapretUI-Setup.exe** по кнопке выше. Запустите установщик и подтвердите запрос прав администратора. Через **Code → Download ZIP** вы получите файлы сайта.
2. Откройте **«Стратегии»**. В строке **Adaptive** нажмите **«Подобрать и включить»**.
3. Дождитесь статуса **«Подключено»** на главной странице и обновите вкладку с нужным сайтом.

![Как открыть «Стратегии» и запустить подбор Adaptive](zui-demo.gif)

> После смены провайдера или сети повторите подбор. Если нужна помощь, откройте раздел **«Инструкция»** в приложении.

## Возможности

| Раздел | Что можно сделать |
| --- | --- |
| **Стратегии** | Сравнить доступность и время ответа YouTube, превью видео, Discord, файлов Discord и X. Выбрать стратегию вручную или доверить подбор Adaptive. |
| **Telegram Desktop** | Нажать «Telegram» в боковом меню и подтвердить подключение к прокси в Telegram на компьютере. |
| **AI Services** | Добавить свой VPN-ключ или подписку и выбрать сервисы для подключения через VPN. Поддерживаются ChatGPT, Codex, Gemini, Claude и Google AI Studio. VPN-подписка в комплект не входит. |
| **Домены** | Добавить сайт в список «Обходить» или в «Исключения», если он лучше работает напрямую. |
| **Статистика и журнал** | Посмотреть графики подключения и сообщения об ошибках. |
| **Настройки** | Включить автозапуск вместе с Windows, сворачивание в трей и выбрать цветовую тему. |
| **Обновления** | Проверить наличие новой версии, прочитать список изменений и запустить установку. |

## Интерфейс

| Главная | Стратегии | AI Services |
| :---: | :---: | :---: |
| [![Главная](zui-home.png)](zui-home.png) | [![Подбор Adaptive](zui-adaptive.png)](zui-adaptive.png) | [![Выбор нейросетей](zui-ai.png)](zui-ai.png) |

## Чем отличается от сборки Flowseal?

| Задача | [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) | ZapretUI |
| --- | --- | --- |
| Проверить стратегии | В меню `service.bat` выбрать `Run Tests` | В разделе «Стратегии» запустить проверку и сравнить результаты по сервисам |
| Запустить подключение | Запустить выбранный файл `general*.bat` | Нажать «Подключить» или запустить подбор Adaptive |
| Настроить автозапуск | Выбрать `Install Service` в меню `service.bat` | Включить автозапуск в настройках приложения |

## О проекте

ZapretUI разработан энтузиастом с помощью Codex. Основные технологии взяты из проекта [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube).

## Лицензии

Собственный код ZapretUI распространяется по [лицензии MIT](LICENSE). © 2026 ZELECOMPANY LTD.

У сторонних компонентов свои авторы и условия использования. В [списке компонентов](THIRD_PARTY_NOTICES.md) указаны их версии, лицензии и ссылки на исходники. [Полные тексты лицензий и уведомлений](THIRD_PARTY_LICENSES.txt) доступны отдельным файлом.

Начиная с версии 1.0.2 эти документы также можно открыть без интернета в **Настройки → О программе**.
