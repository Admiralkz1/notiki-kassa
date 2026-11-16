# Notiki kassa

Автономная Windows-касса (WPF, .NET Framework 4.8, SQLite) для внутреннего учёта продаж. Полное ТЗ — в задаче проекта.

## Состояние
Реализовано: NC-01 (основа, миграции, первый запуск, вход) и NC-02 (роли, сотрудники, категории, товары/услуги, фото).
Не реализовано: продажи, смены, возвраты, аналитика, резервное копирование, установщик (NC-03…NC-06).

## Структура
- `src/Notikikassa.Core` — бизнес-логика (netstandard2.0), без зависимостей от UI и БД.
- `src/Notikikassa.Data` — SQLite (System.Data.SQLite), миграции, репозитории (net48, x86).
- `src/Notikikassa.Desktop` — WPF/MVVM (net48, x86).
- `tests/` — Core.Tests (net8.0, запускаются на любой ОС), Data.Tests (net48, только Windows).

## Сборка и тесты (Windows)
```
dotnet build Notikikassa.sln -c Release
dotnet test tests/Notikikassa.Core.Tests
dotnet test tests/Notikikassa.Data.Tests
```
Данные: `%ProgramData%\Notikikassa\{Data,Images\Products,Backups}`.
