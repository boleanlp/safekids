# Kids Time Control

Блокировка компьютера ребёнка (Windows) по расписанию с управлением через Telegram-бота.

- Инструкция по установке: [Инструкция.md](Инструкция.md)
- Скачать программу: раздел [Releases](https://github.com/boleanlp/safekids/releases/latest), файл `SafeKids.exe`
- Программа обновляется сама из последнего релиза (раз в сутки или по команде `/update` в боте).

Сборка: `dotnet publish -c Release` (.NET 8, Windows x64, один exe-файл).

Прежнее название — SafeKids: оно осталось у репозитория, файла `SafeKids.exe`, папок и задач Windows, чтобы установленные версии могли обновиться и не потеряли настройки.

Проверки: `tests/core` (служба без Windows) и `tests/windows.ps1` (обновление и экраны на Windows, запускается в GitHub Actions).

Шрифты Nunito и Literata — по лицензии SIL OFL, тексты в папке `fonts`.
