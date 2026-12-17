# Резервное копирование и восстановление

Соберите утилиту на машине с .NET 10 и разместите опубликованные файлы рядом друг с другом. Для PostgreSQL установите клиентские утилиты той же версии, что и сервер, и добавьте их в `PATH` либо задайте `WAREHOUSE_PG_BIN`.

```sh
dotnet publish tools/Warehouse.Backup -c Release -o ./publish/backup
```

## Ежедневные копии

Выделите под архивы каталог с доступом только для учётной записи резервного копирования и сотрудников, которые восстанавливают базу. Для PostgreSQL настройте `PGSERVICE` и файл паролей libpq для этой учётной записи. Профиль выбирает рабочую базу и параметры подключения. Для SQLite укажите путь к рабочему файлу, включая каталог с его WAL.

```sh
PGSERVICE=warehouse-backup dotnet ./publish/backup/Warehouse.Backup.dll postgres backup /backup/warehouse/postgres
dotnet ./publish/backup/Warehouse.Backup.dll sqlite backup /data/warehouse.sqlite3 /backup/warehouse/sqlite
```

Утилита создаёт архив с датой и временем UTC в имени. PostgreSQL копируется через `pg_dump` в custom-формате. SQLite копируется через Online Backup API с проверкой целостности и внешних ключей. Незавершённая запись остаётся временным файлом до завершения операции, а готовый архив публикуется без перезаписи имеющегося.

Пример ежедневного расписания для `crontab` под учётной записью резервного копирования. Укажите абсолютные пути на целевой машине. Для режима, которого на этой машине нет, пропустите соответствующую строку.

```cron
15 2 * * * PGSERVICE=warehouse-backup /usr/bin/dotnet /opt/warehouse/backup/Warehouse.Backup.dll postgres backup /backup/warehouse/postgres
30 2 * * * /usr/bin/dotnet /opt/warehouse/backup/Warehouse.Backup.dll sqlite backup /data/warehouse.sqlite3 /backup/warehouse/sqlite
```

Для автономной установки на Windows используйте ежедневный триггер планировщика задач. Укажите рабочий файл SQLite и архивный каталог, доступные выбранной учётной записи.

```powershell
$action = New-ScheduledTaskAction -Execute 'C:\Program Files\dotnet\dotnet.exe' `
  -Argument '"C:\Warehouse\backup\Warehouse.Backup.dll" sqlite backup "C:\Warehouse\data\warehouse.sqlite3" "D:\WarehouseBackups\sqlite"'
$trigger = New-ScheduledTaskTrigger -Daily -At '02:30'
Register-ScheduledTask -TaskName 'Warehouse SQLite Backup' -Action $action -Trigger $trigger
```

После первого запуска проверьте код завершения и наличие нового архива. Настройте уведомление при ненулевом коде или при возрасте последней готовой копии больше 24 часов. Регулярно переносите копии на отдельное хранилище с доступом по учётной записи резервного копирования.

## Восстановление

SQLite восстанавливайте в новый файл. Для PostgreSQL используйте профиль сервера восстановления и роль с правом `CREATEDB`. Утилита создаёт новую БД из `template0`, восстанавливает данные одной транзакцией и прекращает операцию, если указанное имя уже существует. Восстанавливаемая роль становится владельцем объектов. При рабочем переключении выдайте клиентской роли права согласно настройкам целевой среды.

```sh
dotnet ./publish/backup/Warehouse.Backup.dll sqlite restore /backup/warehouse/sqlite/warehouse-sqlite-20261217T023000000Z.sqlite3 /data/warehouse-restore.sqlite3
PGSERVICE=warehouse-recovery dotnet ./publish/backup/Warehouse.Backup.dll postgres restore /backup/warehouse/postgres/warehouse-postgres-20261217T021500000Z.dump warehouse_restore_20261217
```

При ошибке загрузки PostgreSQL транзакция откатывается, а новая пустая БД остаётся для диагностики. Для повтора выберите новое имя. Храните параметры подключения и учётные записи отдельным способом, чтобы их можно было восстановить вместе с доступом к данным.

Перед переключением откройте восстановленное хранилище в клиенте и сверяйте номера и статусы документов, количества и стоимость остатков, исходные и сторнирующие движения и аудит. Запишите время от начала восстановления до открытия рабочего пространства. Возраст точки восстановления измеряйте от UTC в имени выбранного архива до начала проверки. Цели для рабочего стенда — возраст до 24 часов и восстановление до 4 часов.

## Проверка в CI

`BackupRestoreTests` восстанавливает обе БД отдельно от исходных, сравнивает содержимое четырёх наборов данных и открывает рабочее пространство клиента через восстановленное хранилище. Проверка SQLite удерживает открытые подключения и незавершённое изменение. Проверка PostgreSQL запускает реальные `pg_dump`, `createdb` и `pg_restore`. В подробном журнале тестов выводятся `snapshot_age_seconds` и `restore_to_workspace_seconds`.

Контрольный прогон 17 декабря 2026 года на Windows с локальным PostgreSQL 17 использовал тестовые проводки с дробным количеством и сторно. Возраст копии к открытию рабочего пространства составил 0,048 с для SQLite и 1,155 с для PostgreSQL. От начала восстановления до открытия рабочего пространства прошло 0,036 с и 0,885 с соответственно. Для оценки рабочего RPO и RTO повторите замер на хосте и объёме данных, для которых настроено ежедневное задание.
