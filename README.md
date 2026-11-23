# Notiki kassa

Автономная Windows-касса (WPF, .NET Framework 4.8, SQLite) для внутреннего учёта продаж. Полное ТЗ — в задаче проекта.

## Состояние
Реализованы этапы NC-01…NC-06: вход и роли, каталог с фото, касса, смены, история и возвраты, аналитика, резервное копирование и восстановление, установщик.
Не проверено автоматически: работа на реальных Windows 8.1/10/11 — см. `docs/ACCEPTANCE.md`.
Руководство по эксплуатации: `docs/OPERATIONS.md`.

## Структура
- `src/Notikikassa.Core` — бизнес-логика (netstandard2.0), без зависимостей от UI и БД.
- `src/Notikikassa.Data` — SQLite (System.Data.SQLite), миграции, репозитории (net48, x86).
- `src/Notikikassa.Desktop` — WPF/MVVM (net48, x86).
- `installer/` — скрипт Inno Setup (`Notikikassa-Setup.exe`).
- `tests/` — Core.Tests (net8.0, запускаются на любой ОС), Data.Tests (net48, только Windows).

## Сборка и тесты (Windows)
```
dotnet build Notikikassa.sln -c Release
dotnet test tests/Notikikassa.Core.Tests
dotnet test tests/Notikikassa.Data.Tests
```
Данные: `%ProgramData%\Notikikassa\{Data,Images\Products,Backups}`.
