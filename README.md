# RipperWorks

**A free, non-commercial Windows desktop mod manager for Cyberpunk 2077.**

[Download v1.0.5 for Windows x64](https://github.com/GloomyClaw/RipperWorks/releases/download/v1.0.5/RipperWorks-v1.0.5-win-x64.zip) · [All releases](https://github.com/GloomyClaw/RipperWorks/releases) · [Changelog](CHANGELOG.md) · [Русский](#русский)

RipperWorks brings local mod management and Nexus Mods integration together in one desktop application. Manage your archives, inspect installation plans, install or remove mods, and keep track of their versions and dependencies.

## Features

- Local mod library with groups, search, archive analysis and detailed mod cards.
- ZIP, 7z and RAR archive support, including supported FOMOD installation workflows.
- Individual and batch installation and removal, file ownership tracking, conflict inspection and recovery mechanisms.
- Integrated Nexus Mods browser, shortlist, download queue and NXM link handling.
- Nexus metadata, update checks, requirements and local reverse dependencies (mods already known to your library or downloads).
- Game-folder diagnostics, cleanup and backup restoration tools.
- English and Russian interfaces.

## What's new in v1.0.5

The application now has its branded icon and a cleaner portable distribution. The root folder contains only `RipperWorks.exe`, `app/` (application files and bundled runtime), and `licenses/`. No separate .NET installation is needed. Application functionality and dependencies are unchanged from v1.0.4.

## Download and setup

1. Download the [latest Windows x64 ZIP](https://github.com/GloomyClaw/RipperWorks/releases/latest) from Releases. Choose the compiled application ZIP, not the Source code archive.
2. Extract the entire archive into a folder of your choice. Keep the `app/` and `licenses/` folders alongside the root `RipperWorks.exe`. Do not move the executable on its own.
3. Run `RipperWorks.exe` as a regular Windows user, without elevation.
4. In Settings, specify your Cyberpunk 2077 game folder and mod library folder, then save the settings.
5. For Nexus integration, sign in to Nexus Mods in the application and complete authorization in your system browser.

### Requirements

- 64-bit Windows on a version supported by .NET 10.
- Cyberpunk 2077 installed for game-file management.
- Microsoft Edge WebView2 Runtime (Evergreen) for the integrated browser. If missing, install it from [Microsoft](https://developer.microsoft.com/microsoft-edge/webview2/).
- Internet connection and a Nexus Mods account for authenticated Nexus features.

The distribution includes the .NET 10 desktop runtime. A separate .NET SDK or runtime installation is not required to run the application.

### Nexus Mods downloads

Register RipperWorks as the NXM handler in its settings if you want to send mod-manager downloads to it. On Nexus Mods, select **Mod Manager Download** (sometimes labeled Vortex), then follow the website's download flow. Supported free-account NXM downloads can be initiated from either the integrated browser or your external browser.

The integrated website and the application's OAuth sign-in have separate sessions. Sign in to the website as needed, preferably with the same account.

Personal API keys are no longer supported. Manual Download inside the integrated browser is not supported; you can download an archive separately and manage it locally. Premium-specific automatic download workflows are not part of this release. Nexus account permissions and content restrictions apply.

RipperWorks is an independent third-party application, not an official Nexus Mods or CD PROJEKT RED product.

### Upgrading from an earlier version

Close RipperWorks, back up your application data and mod files, then extract the new ZIP into a separate folder. By default, application data is stored in `%LOCALAPPDATA%\RipperWorks`, independently of the executable folder. Preserve your existing data, mod library and download folders. Start the new executable, verify the paths in Settings, and sign in to Nexus again if required. Register the NXM handler again if it still points at the old executable.

Migration from v1.0.3 was verified on a representative synthetic profile. Keep backups; downgrade compatibility is not guaranteed.

Versions v1.0.1–v1.0.3 remain available as historical source tags and are no longer supported. Use the current stable release, v1.0.5. The v1.0.4 binary release remains available in the release history.

## Building from source

The public repository contains the six application projects. Internal tests and development tooling are not included.

Install the .NET SDK **10.0.405**, as pinned in `global.json`, on Windows and run:

```powershell
dotnet build .\RipperWorks.sln -c Release
```

To create the portable Windows x64 release ZIP, run the included packaging script on Windows x64 with PowerShell 7 or later (the output directory must not already exist):

```powershell
pwsh -File .\build\Publish-WinX64.ps1
```

See [Publish-WinX64.ps1](build/Publish-WinX64.ps1) for the output directory option. The script creates the ZIP and SHA256SUMS.txt under `artifacts/win-x64` by default.

## Feedback and licensing

Report reproducible problems via [GitHub Issues](https://github.com/GloomyClaw/RipperWorks/issues). Include the version, what you were doing and steps to reproduce the issue. Remove personal information, credentials, cookies and tokens from any logs you share.

RipperWorks is free to use. No open-source license has been granted at this time. Public availability of the source does not grant additional rights to redistribute or modify it. See [Third-party notices](THIRD-PARTY-NOTICES.md) for component licenses.

---

## Русский

**RipperWorks — бесплатный некоммерческий менеджер модов для Cyberpunk 2077 под Windows.**

[Скачать v1.0.5 для Windows x64](https://github.com/GloomyClaw/RipperWorks/releases/download/v1.0.5/RipperWorks-v1.0.5-win-x64.zip) · [Все релизы](https://github.com/GloomyClaw/RipperWorks/releases) · [История изменений](CHANGELOG.md#русский)

RipperWorks объединяет управление локальной библиотекой модов и интеграцию с Nexus Mods. В приложении можно организовывать архивы, анализировать содержимое, проверять план установки, устанавливать и удалять моды, отслеживать версии и зависимости.

### Возможности

- Библиотека модов с группами, поиском, анализом архивов и подробными карточками.
- Поддержка ZIP, 7z, RAR и поддерживаемых сценариев установки FOMOD.
- Одиночная и пакетная установка и удаление, учёт принадлежности файлов, просмотр конфликтов и механизмы восстановления.
- Встроенный браузер Nexus Mods, подборка, очередь загрузок и обработка NXM-ссылок.
- Метаданные Nexus, проверка обновлений, требования и локальные обратные зависимости — среди модов, известных библиотеке или загрузкам.
- Диагностика папки игры, очистка и восстановление резервных копий.
- Русский и английский интерфейсы.

### Что нового в v1.0.5

Добавлена фирменная иконка и упорядочена структура портативной поставки. В корне находятся только `RipperWorks.exe`, `app/` (файлы приложения и встроенная среда выполнения) и `licenses/`. Отдельная установка .NET не нужна. Функциональность и зависимости не изменились относительно v1.0.4.

### Установка

1. Скачайте готовый ZIP для Windows x64 со [страницы релизов](https://github.com/GloomyClaw/RipperWorks/releases/latest), а не архив Source code.
2. Полностью распакуйте архив в отдельную папку. Сохраняйте каталоги `app/` и `licenses/` рядом с корневым `RipperWorks.exe`. Не переносите EXE отдельно от остальных файлов.
3. Запустите `RipperWorks.exe` без прав администратора.
4. В настройках укажите папку Cyberpunk 2077 и папку библиотеки модов, затем сохраните настройки.
5. Для интеграции с Nexus Mods выполните вход в приложении и завершите авторизацию в системном браузере.

### Системные требования

- 64-разрядная Windows, поддерживаемая .NET 10.
- Установленная Cyberpunk 2077 для работы с файлами игры.
- Microsoft Edge WebView2 Runtime (Evergreen) для встроенного браузера. При его отсутствии установите компонент [с сайта Microsoft](https://developer.microsoft.com/microsoft-edge/webview2/).
- Интернет и аккаунт Nexus Mods для функций, требующих авторизации.

Среда выполнения .NET 10 уже включена в поставку. Для запуска программы отдельно устанавливать .NET SDK или Desktop Runtime не нужно.

### Загрузка модов с Nexus Mods

Для получения NXM-ссылок зарегистрируйте RipperWorks как обработчик NXM в настройках. На странице мода используйте **Mod Manager Download** (иногда обозначается как Vortex), затем следуйте инструкциям сайта. Поддерживаемые загрузки для бесплатного аккаунта работают через встроенный и внешний браузеры.

Вход на сайт во встроенном браузере и авторизация самого приложения — отдельные сеансы. При необходимости войдите на сайт, желательно под тем же аккаунтом.

Personal API Key больше не поддерживается. Ручная загрузка через встроенный браузер недоступна; архив можно скачать отдельно и добавить в локальную библиотеку. Специальные автоматические сценарии Premium в этой версии не реализованы. Действуют ограничения аккаунта и правила доступа Nexus Mods.

RipperWorks — независимое стороннее приложение, не официальный продукт Nexus Mods или CD PROJEKT RED.

### Обновление предыдущей версии

Закройте приложение, сделайте резервную копию его данных и файлов модов, затем распакуйте новую версию в отдельную папку. По умолчанию данные приложения находятся в `%LOCALAPPDATA%\RipperWorks`, отдельно от исполняемого файла. Сохраните существующие данные, библиотеку и папку загрузок. После запуска проверьте пути в настройках, при необходимости авторизуйтесь в Nexus и повторно зарегистрируйте обработчик NXM, если он указывает на старую версию.

Миграция с v1.0.3 проверена на репрезентативном синтетическом профиле. Сохраняйте резервные копии: обратная совместимость при откате не гарантируется.

Версии v1.0.1–v1.0.3 сохранены как исторические теги исходников и больше не поддерживаются. Для использования рекомендуется актуальная стабильная версия v1.0.5. Бинарный релиз v1.0.4 сохранён в истории релизов.

### Сборка исходников

Для сборки под Windows требуется .NET SDK **10.0.405** (см. `global.json`).

```powershell
dotnet build .\RipperWorks.sln -c Release
```

Для формирования портативного релизного ZIP используйте Windows x64 и PowerShell 7 или новее (выходная папка не должна существовать):

```powershell
pwsh -File .\build\Publish-WinX64.ps1
```

Сценарий [Publish-WinX64.ps1](build/Publish-WinX64.ps1) по умолчанию создаёт ZIP и SHA256SUMS.txt в `artifacts/win-x64`.

### Обратная связь и лицензия

Сообщайте об ошибках в [GitHub Issues](https://github.com/GloomyClaw/RipperWorks/issues), указывая версию, описание проблемы и шаги воспроизведения. Не публикуйте личные данные, токены, cookies и другие секреты в логах.

Программа бесплатна. Открытая лицензия на исходный код на данный момент не предоставлена. Публичный доступ к исходникам сам по себе не предоставляет дополнительных прав на их распространение или модификацию. Лицензии сторонних компонентов приведены в [Third-party notices](THIRD-PARTY-NOTICES.md).
