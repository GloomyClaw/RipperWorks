# RipperWorks

**A free, non-commercial Windows desktop mod manager for Cyberpunk 2077.**

[Windows x64 releases](https://github.com/GloomyClaw/RipperWorks/releases) · [Changelog](CHANGELOG.md) · [Русский](#русский)

RipperWorks brings local mod management and Nexus Mods integration together in one desktop application. Manage your archives, inspect installation plans, install or remove mods, and keep track of their versions and dependencies.

## Features

- Local mod library with groups, search, archive analysis and detailed mod cards.
- ZIP, 7z and RAR archive support, including supported FOMOD installation workflows.
- Individual and batch installation and removal, file ownership tracking, conflict inspection and recovery mechanisms.
- Integrated Nexus Mods browser, shortlist, download queue and NXM link handling.
- Nexus metadata, update checks, requirements and local reverse dependencies (mods already known to your library or downloads).
- Game-folder diagnostics, cleanup and backup restoration tools.
- Built-in English and Russian, plus eight installable language packs: German, Polish, Simplified Chinese, Spanish, French, Brazilian Portuguese, Japanese and Korean.

## Application updates and languages in v1.0.6

The Full + Online GitHub distribution checks for compatible stable application releases at the fixed official GitHub origin. Before staging, it verifies the signed manifest and checks the ZIP and file inventory against it. Download and preparation do not install the update. Installation requires separate consent, waits for RipperWorks to close, and restarts it from the same path. An interrupted replacement is examined on the next launch so the verified transaction can be recovered or, when safe, rolled back. Application data, mod files and installed language packs are outside the replacement.

Under **Settings**, import a language-pack JSON file manually or refresh the separately signed official catalog and choose a package. The app verifies the catalog and package contents before installing an official package. Choose the active language separately; supported screens update without a restart, and missing translations fall back to English. The catalog is published independently of app releases. Distribution of both online features through Nexus Mods is subject to Nexus review; approval is not in hand.

## Download and setup

1. Download the [latest Windows x64 ZIP](https://github.com/GloomyClaw/RipperWorks/releases/latest) from Releases. Choose the compiled application ZIP, not the Source code archive.
2. Extract the entire archive into a folder of your choice. Keep its files together.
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

Install v1.0.6 manually using the steps below. The published v1.0.5 does not have an application updater and cannot install the first updater-capable version itself.

Close RipperWorks, back up your application data and mod files, then extract the new ZIP into a separate folder. By default, application data is stored in `%LOCALAPPDATA%\RipperWorks`, independently of the executable folder. Preserve your existing data, mod library and download folders. Start the new executable, verify the paths in Settings, and sign in to Nexus again if required. Register the NXM handler again if it still points at the old executable.

Migration from v1.0.3 was verified on a representative synthetic profile. Keep backups; downgrade compatibility is not guaranteed.

Versions v1.0.1–v1.0.3 remain available as historical source tags and are no longer supported.

## Building from source

The public sources include the application, the Full-profile UpdateHost, the portable build scripts and the public verification keys. Internal tests and development tooling are not included. Install the .NET SDK **10.0.405**, as pinned in `global.json`, and PowerShell 7 on Windows x64.

To reproduce the unsigned Full + Online program tree from the v1.0.6 source checkout, use an unused output path:

```powershell
.\build\Publish-WinX64.ps1 -OutputDirectory 'C:\RW-v106-build' -UpdateProfile Full -UpdatePublicKey .\keys\application-update.spki.der -LanguageProfile Online -LanguagePublicKey .\keys\language-catalog.spki.der
```

The output includes `layout-to-sign.json`, not a signed release ZIP. Verify the public pins against `keys/SHA256SUMS.txt` and the approved release fingerprints. Official signing and release publication are separate from building from source. Keep `RipperWorks.exe`, `app/` and `licenses/` together.

## Feedback and licensing

Report reproducible problems via [GitHub Issues](https://github.com/GloomyClaw/RipperWorks/issues). Include the version, what you were doing and steps to reproduce the issue. Remove personal information, credentials, cookies and tokens from any logs you share.

RipperWorks is free to use. No open-source license has been granted at this time. Public availability of the source does not grant additional rights to redistribute or modify it. See [Third-party notices](THIRD-PARTY-NOTICES.md) for component licenses.

---

## Русский

**RipperWorks — бесплатный некоммерческий менеджер модов для Cyberpunk 2077 под Windows.**

[Релизы для Windows x64](https://github.com/GloomyClaw/RipperWorks/releases) · [История изменений](CHANGELOG.md#русский)

RipperWorks объединяет управление локальной библиотекой модов и интеграцию с Nexus Mods. В приложении можно организовывать архивы, анализировать содержимое, проверять план установки, устанавливать и удалять моды, отслеживать версии и зависимости.

### Возможности

- Библиотека модов с группами, поиском, анализом архивов и подробными карточками.
- Поддержка ZIP, 7z, RAR и поддерживаемых сценариев установки FOMOD.
- Одиночная и пакетная установка и удаление, учёт принадлежности файлов, просмотр конфликтов и механизмы восстановления.
- Встроенный браузер Nexus Mods, подборка, очередь загрузок и обработка NXM-ссылок.
- Метаданные Nexus, проверка обновлений, требования и локальные обратные зависимости — среди модов, известных библиотеке или загрузкам.
- Диагностика папки игры, очистка и восстановление резервных копий.
- Встроенные русский и английский и восемь устанавливаемых языков: немецкий, польский, упрощённый китайский, испанский, французский, бразильский португальский, японский и корейский.

### Обновления приложения и языки в v1.0.6

Сборка Full + Online для GitHub проверяет совместимые стабильные выпуски приложения по фиксированному официальному адресу GitHub. Перед подготовкой обновления проверяются подпись манифеста, ZIP и список файлов. Подготовка не устанавливает обновление: установка требует отдельного согласия, ждёт закрытия RipperWorks и запускает приложение по прежнему пути. После прерывания программа проверяет состояние операции, чтобы продолжить восстановление или, если это безопасно, выполнить откат. Данные приложения, моды и установленные языковые пакеты не заменяются.

В настройках можно импортировать языковой пакет из JSON вручную или запросить отдельно подписанный официальный каталог и выбрать пакет из него. Приложение проверяет каталог и содержимое пакета перед установкой. Активный язык выбирается отдельно: поддерживаемые экраны обновляются без перезапуска, отсутствующие строки берутся из английского словаря. Каталог публикуется независимо от выпусков приложения. Распространение обеих онлайн-функций через Nexus Mods требует проверки площадки; согласование пока не получено.

### Установка

1. Скачайте готовый ZIP для Windows x64 со [страницы релизов](https://github.com/GloomyClaw/RipperWorks/releases/latest), а не архив Source code.
2. Полностью распакуйте архив в отдельную папку.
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

Установите v1.0.6 вручную по инструкции ниже. В опубликованной v1.0.5 нет обновлятора приложения, поэтому она не может сама установить первый выпуск с этой функцией.

Закройте приложение, сделайте резервную копию его данных и файлов модов, затем распакуйте новую версию в отдельную папку. По умолчанию данные приложения находятся в `%LOCALAPPDATA%\RipperWorks`, отдельно от исполняемого файла. Сохраните существующие данные, библиотеку и папку загрузок. После запуска проверьте пути в настройках, при необходимости авторизуйтесь в Nexus и повторно зарегистрируйте обработчик NXM, если он указывает на старую версию.

Миграция с v1.0.3 проверена на репрезентативном синтетическом профиле. Сохраняйте резервные копии: обратная совместимость при откате не гарантируется.

Версии v1.0.1–v1.0.3 сохранены как исторические теги исходников и больше не поддерживаются.

### Сборка исходников

Публичные исходники содержат приложение, UpdateHost для Full, сценарии переносимой сборки и открытые ключи проверки. Внутренние тесты и инструменты разработки не входят в публичный экспорт. Для сборки под Windows x64 нужны .NET SDK **10.0.405** (см. `global.json`) и PowerShell 7. Выполните в исходниках v1.0.6, указав ещё не существующий каталог:

```powershell
.\build\Publish-WinX64.ps1 -OutputDirectory 'C:\RW-v106-build' -UpdateProfile Full -UpdatePublicKey .\keys\application-update.spki.der -LanguageProfile Online -LanguagePublicKey .\keys\language-catalog.spki.der
```

Этот шаг создаёт дерево программы и `layout-to-sign.json`, но не подписанный релизный ZIP. Сверьте открытые ключи с `keys/SHA256SUMS.txt` и утверждёнными отпечатками релиза. Официальное подписание и публикация — отдельные действия. Не разделяйте `RipperWorks.exe`, `app/` и `licenses/`.

### Обратная связь и лицензия

Сообщайте об ошибках в [GitHub Issues](https://github.com/GloomyClaw/RipperWorks/issues), указывая версию, описание проблемы и шаги воспроизведения. Не публикуйте личные данные, токены, cookies и другие секреты в логах.

Программа бесплатна. Открытая лицензия на исходный код на данный момент не предоставлена. Публичный доступ к исходникам сам по себе не предоставляет дополнительных прав на их распространение или модификацию. Лицензии сторонних компонентов приведены в [Third-party notices](THIRD-PARTY-NOTICES.md).
