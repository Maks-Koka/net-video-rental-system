/* =============================================================================
   Лаб. 08 — реплікація довідника фільмів подіями Каталогу.
   Ідемпотентна міграція: виконується при КОЖНОМУ старті після схеми Лаб. 01.

   1) dbo.ProcessedEvents — журнал оброблених подій (ідемпотентність споживача).
      EventId — PRIMARY KEY: повторна вставка того самого EventId порушує ключ
      (помилка 2627) і означає «подію вже оброблено». Запис робиться в ОДНІЙ
      транзакції з оновленням копії фільму.
   2) dbo.Movies.CatalogChangedAt — час зміни в Каталозі, яку вже застосовано:
      подія, що прийшла пізніше за новішу (out-of-order), не перезаписує дані.
   3) dbo.Movies.IsDeletedInCatalog — фільм видалено в Каталозі. Рядок копії
      лишається: на нього посилаються історичні RentalItems.
   ============================================================================= */

IF OBJECT_ID(N'dbo.ProcessedEvents', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ProcessedEvents
    (
        EventId     UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_ProcessedEvents PRIMARY KEY,
        EventType   NVARCHAR(200)    NOT NULL,
        Consumer    NVARCHAR(200)    NOT NULL,
        ProcessedAt DATETIME2(3)     NOT NULL CONSTRAINT DF_ProcessedEvents_ProcessedAt DEFAULT SYSUTCDATETIME()
    );
END
GO

IF COL_LENGTH(N'dbo.Movies', N'CatalogChangedAt') IS NULL
    ALTER TABLE dbo.Movies ADD CatalogChangedAt DATETIME2(3) NULL;
GO

IF COL_LENGTH(N'dbo.Movies', N'IsDeletedInCatalog') IS NULL
    ALTER TABLE dbo.Movies ADD IsDeletedInCatalog BIT NOT NULL
        CONSTRAINT DF_Movies_IsDeletedInCatalog DEFAULT 0;
GO
