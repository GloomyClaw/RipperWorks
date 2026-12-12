# Changelog

## v1.0.5 — branding and portable distribution

[Download](https://github.com/GloomyClaw/RipperWorks/releases/tag/v1.0.5) · [Русский](#русский)

- Added the branded, multi-resolution application icon to the executable and main window.
- Reorganized the self-contained Windows x64 package: `RipperWorks.exe` at the root, application files and the .NET runtime in `app/`, and third-party notices in `licenses/`.
- Added a reproducible packaging workflow using the standard .NET apphost, without a separate launcher or single-file bundling.
- No changes to application functionality, database schemas or dependency versions.
- Targeted release checks covered startup, paths with spaces and Cyrillic characters, shortcuts, IPC, WPF, WebView2 and offline OAuth/NXM argument handling. The full 2,240-test regression belongs to v1.0.4; it was not repeated for this packaging update.

When upgrading, extract the new archive into a separate folder and use the new root executable. Keep your user data and mod library intact. Re-register the NXM handler if needed.

## v1.0.4 — first stable public binary release

[Download](https://github.com/GloomyClaw/RipperWorks/releases/tag/v1.0.4) · [Русский](#русский)

### Nexus Mods integration

- Replaced Personal API Key authentication with OAuth using PKCE and the system browser.
- Added local session restoration and sign-out.
- Restored supported Free NXM download workflows from both the integrated and external browsers.
- Restored Nexus metadata, file selection, update checks and requirements with account-aware access restrictions.
- Adult content remains restricted when authorization cannot be confirmed.
- Local reverse dependency display includes relevant locally known mods.
- Manual Download inside the integrated browser is no longer supported; use Mod Manager Download or import an archive obtained separately.

### Reliability and platform

- Improved download publication and handling of concurrent operations.
- Updated to .NET 10 LTS (runtime and Windows Desktop 10.0.16).
- Updated native SQLite to 3.54.0 and SharpCompress to 0.50.12.
- Verified migration from a representative v1.0.3 profile, database integrity and repeated startup.
- Completed the internal release regression: 2,240 tests passed, with no failures or skipped tests.

### Release notes

The Windows x64 ZIP includes the .NET runtime. WebView2 Evergreen is a separate system dependency. Premium-specific automatic download workflows are not included. Historical tags v1.0.1–v1.0.3 are unsupported source snapshots.

The security review covered the shipped components and used API paths. SharpCompress advisory [GHSA-7jcq-g98g-83v5](https://github.com/advisories/GHSA-7jcq-g98g-83v5) has a documented metadata discrepancy: the guard was confirmed in the synchronous API used by RipperWorks; this is not a claim that the advisory is resolved for every library API.

---

## Русский

## v1.0.5 — фирменная иконка и портативная поставка

[Скачать](https://github.com/GloomyClaw/RipperWorks/releases/tag/v1.0.5)

- Фирменная многоразмерная иконка добавлена в EXE и главное окно.
- Упорядочена автономная поставка Windows x64: в корне `RipperWorks.exe`, файлы приложения и среда .NET в `app/`, уведомления и лицензии в `licenses/`.
- Добавлен воспроизводимый сценарий упаковки на штатном .NET apphost без отдельного лаунчера и объединения библиотек в один файл.
- Функциональность, схемы баз данных и версии зависимостей не изменены.
- Целевые проверки охватывали запуск, пути с пробелами и кириллицей, ярлыки, IPC, WPF, WebView2 и офлайн-передачу аргументов OAuth/NXM. Полная регрессия из 2240 тестов относится к v1.0.4 и для этого обновления не повторялась.

При обновлении распакуйте новый архив в отдельную папку и используйте новый корневой EXE. Сохраните пользовательские данные и библиотеку модов. При необходимости повторно зарегистрируйте обработчик NXM.

## v1.0.4 — первый стабильный публичный бинарный релиз

[Скачать](https://github.com/GloomyClaw/RipperWorks/releases/tag/v1.0.4)

### Интеграция с Nexus Mods

- Авторизация через OAuth с PKCE и системным браузером вместо Personal API Key.
- Восстановление локальной сессии и выход из аккаунта.
- Восстановлены поддерживаемые Free NXM-загрузки через встроенный и внешний браузеры.
- Восстановлены метаданные Nexus, выбор файлов, проверка обновлений и требования с учётом разрешений аккаунта.
- Взрослый контент остаётся ограниченным, если разрешение на доступ не подтверждено.
- Отображение локальных обратных зависимостей учитывает соответствующие известные приложению моды.
- Manual Download через встроенный браузер больше не поддерживается; используйте Mod Manager Download или добавьте отдельно скачанный архив.

### Надёжность и платформа

- Улучшены публикация загруженных архивов и обработка конкурентных операций.
- Переход на .NET 10 LTS (runtime и Windows Desktop 10.0.16).
- Обновлены нативная SQLite до 3.54.0 и SharpCompress до 0.50.12.
- Проверены миграция репрезентативного профиля v1.0.3, целостность баз данных и повторный запуск.
- Завершена внутренняя регрессия: 2240 успешных тестов, без отказов и пропусков.

### Примечания

ZIP для Windows x64 включает среду выполнения .NET. WebView2 Evergreen — отдельный системный компонент. Специальные автоматические сценарии Premium не входят в релиз. Исторические теги v1.0.1–v1.0.3 содержат неподдерживаемые снимки исходников.

Аудит безопасности охватывал поставляемые компоненты и используемые пути API. Для SharpCompress [GHSA-7jcq-g98g-83v5](https://github.com/advisories/GHSA-7jcq-g98g-83v5) документировано расхождение метаданных: наличие защитной проверки подтверждено в используемом RipperWorks синхронном API, но это не означает закрытие advisory для всех API библиотеки.
