-- Sample database for manual / integration testing of tsqlinspect.
-- sqlcmd -S "(localdb)\MSSQLLocalDB" -I -f 65001 -i tests\sample-db.sql
IF DB_ID(N'TsqlInspectSample') IS NOT NULL
BEGIN
    ALTER DATABASE TsqlInspectSample SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE TsqlInspectSample;
END
GO
CREATE DATABASE TsqlInspectSample;
GO
ALTER DATABASE TsqlInspectSample SET AUTO_CLOSE OFF; -- Express/LocalDB default is ON, which flushes the plan cache
ALTER DATABASE TsqlInspectSample SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, INTERVAL_LENGTH_MINUTES = 1, QUERY_CAPTURE_MODE = ALL);
GO
USE TsqlInspectSample;
GO
CREATE SCHEMA sales;
GO
CREATE TYPE dbo.Phone FROM varchar(20) NULL;
GO
CREATE TYPE sales.OrderLine AS TABLE (
    ProductId int NOT NULL PRIMARY KEY,
    Quantity int NOT NULL CHECK (Quantity > 0)
);
GO
CREATE SEQUENCE sales.InvoiceNumber AS int START WITH 1000 INCREMENT BY 1;
GO
CREATE TABLE dbo.Customers (
    CustomerId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_Customers PRIMARY KEY,
    Name nvarchar(100) NOT NULL,
    Email varchar(200) NULL CONSTRAINT UQ_Customers_Email UNIQUE,
    Phone dbo.Phone,
    CreatedAt datetime2(3) NOT NULL CONSTRAINT DF_Customers_CreatedAt DEFAULT (sysutcdatetime()),
    Code varchar(10) COLLATE Latin1_General_BIN NULL
);
EXEC sys.sp_addextendedproperty N'MS_Description', N'顧客マスタ', N'SCHEMA', N'dbo', N'TABLE', N'Customers';
EXEC sys.sp_addextendedproperty N'MS_Description', N'顧客名', N'SCHEMA', N'dbo', N'TABLE', N'Customers', N'COLUMN', N'Name';
GO
CREATE TABLE sales.Products (
    ProductId int NOT NULL CONSTRAINT PK_Products PRIMARY KEY,
    Name nvarchar(100) NOT NULL,
    Price decimal(10,2) NOT NULL CONSTRAINT CK_Products_Price CHECK (Price >= 0)
);
GO
CREATE TABLE sales.Orders (
    OrderId int IDENTITY(1,1) NOT NULL,
    CustomerId int NOT NULL,
    OrderDate date NOT NULL CONSTRAINT DF_Orders_OrderDate DEFAULT (CONVERT(date, getdate())),
    Status varchar(20) NOT NULL CONSTRAINT DF_Orders_Status DEFAULT ('Open'),
    Total decimal(18,2) NULL,
    CONSTRAINT PK_Orders PRIMARY KEY CLUSTERED (OrderId),
    CONSTRAINT FK_Orders_Customers FOREIGN KEY (CustomerId) REFERENCES dbo.Customers (CustomerId),
    CONSTRAINT CK_Orders_Status CHECK (Status IN ('Open', 'Shipped', 'Cancelled'))
);
CREATE NONCLUSTERED INDEX IX_Orders_Customer ON sales.Orders (CustomerId, OrderDate DESC) INCLUDE (Total);
CREATE NONCLUSTERED INDEX IX_Orders_Open ON sales.Orders (OrderDate) WHERE Status = 'Open';
GO
CREATE TABLE sales.OrderItems (
    OrderId int NOT NULL,
    LineNumber int NOT NULL,
    ProductId int NOT NULL,
    Quantity int NOT NULL,
    UnitPrice decimal(10,2) NOT NULL,
    LineTotal AS (Quantity * UnitPrice) PERSISTED,
    CONSTRAINT PK_OrderItems PRIMARY KEY (OrderId, LineNumber),
    CONSTRAINT FK_OrderItems_Orders FOREIGN KEY (OrderId) REFERENCES sales.Orders (OrderId) ON DELETE CASCADE,
    CONSTRAINT FK_OrderItems_Products FOREIGN KEY (ProductId) REFERENCES sales.Products (ProductId)
);
GO
CREATE VIEW sales.vw_OrderSummary
AS
SELECT o.OrderId, c.Name AS CustomerName, o.OrderDate, o.Status, SUM(i.LineTotal) AS Amount
FROM sales.Orders o
JOIN dbo.Customers c ON c.CustomerId = o.CustomerId
LEFT JOIN sales.OrderItems i ON i.OrderId = o.OrderId
GROUP BY o.OrderId, c.Name, o.OrderDate, o.Status;
GO
CREATE FUNCTION sales.fn_CustomerTotal (@CustomerId int)
RETURNS decimal(18,2)
AS
BEGIN
    RETURN (SELECT SUM(Total) FROM sales.Orders WHERE CustomerId = @CustomerId);
END
GO
CREATE PROCEDURE sales.usp_GetCustomerOrders
    @CustomerId int,
    @Status varchar(20) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.OrderId, s.OrderDate, s.Status, s.Amount, sales.fn_CustomerTotal(@CustomerId) AS CustomerTotal
    FROM sales.vw_OrderSummary s
    JOIN sales.Orders o ON o.OrderId = s.OrderId
    WHERE o.CustomerId = @CustomerId AND (@Status IS NULL OR s.Status = @Status);
END
GO
CREATE PROCEDURE sales.usp_PlaceOrder
    @CustomerId int,
    @Lines sales.OrderLine READONLY
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @OrderId int;
    INSERT sales.Orders (CustomerId) VALUES (@CustomerId);
    SET @OrderId = SCOPE_IDENTITY();
    INSERT sales.OrderItems (OrderId, LineNumber, ProductId, Quantity, UnitPrice)
    SELECT @OrderId, ROW_NUMBER() OVER (ORDER BY l.ProductId), l.ProductId, l.Quantity, p.Price
    FROM @Lines l JOIN sales.Products p ON p.ProductId = l.ProductId;
    EXEC dbo.usp_Missing @OrderId; -- deferred name resolution: unresolved dependency
END
GO
CREATE TRIGGER sales.trg_Orders_Total ON sales.Orders
AFTER INSERT, UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE o SET Total = (SELECT SUM(LineTotal) FROM sales.OrderItems i WHERE i.OrderId = o.OrderId)
    FROM sales.Orders o JOIN inserted ins ON ins.OrderId = o.OrderId;
END
GO
CREATE SYNONYM dbo.Orders FOR sales.Orders;
GO
-- Data
SET NOCOUNT ON;
INSERT sales.Products (ProductId, Name, Price)
SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), CONCAT(N'Product ', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), ABS(CHECKSUM(NEWID())) % 10000 / 100.0
FROM sys.all_objects;
INSERT dbo.Customers (Name, Email, Code)
SELECT TOP (2000) CONCAT(N'顧客 ', n), CONCAT('user', n, '@example.com'), CONCAT('C', n)
FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
INSERT sales.Orders (CustomerId, OrderDate, Status)
SELECT TOP (50000) ABS(CHECKSUM(NEWID())) % 2000 + 1, DATEADD(day, -(ABS(CHECKSUM(NEWID())) % 700), '2026-11-28'),
       CASE ABS(CHECKSUM(NEWID())) % 10 WHEN 0 THEN 'Cancelled' WHEN 1 THEN 'Open' ELSE 'Shipped' END
FROM sys.all_objects a CROSS JOIN sys.all_objects b;
INSERT sales.OrderItems (OrderId, LineNumber, ProductId, Quantity, UnitPrice)
SELECT o.OrderId, v.n, (o.OrderId * 7 + v.n) % 200 + 1, v.n, 10
FROM sales.Orders o CROSS JOIN (VALUES (1), (2), (3)) v(n);
GO
-- Workload for Query Store / plan cache
DECLARE @i int = 0, @c int;
WHILE @i < 30
BEGIN
    SET @c = @i * 37 % 2000 + 1;
    EXEC sales.usp_GetCustomerOrders @CustomerId = @c;
    SELECT COUNT(*) FROM sales.Orders WHERE Status = 'Open' AND Total IS NULL;
    SELECT * FROM dbo.Customers WHERE Code = N'C123'; -- implicit conversion (varchar column vs nvarchar literal)
    SET @i += 1;
END
GO
-- Tuning playground for `tsqlinspect tune` (deliberate problems: heap, unindexed FK, duplicate index, non-inlinable scalar UDF,
-- a procedure with code smells, implicit conversion).
CREATE TABLE dbo.AuditLog (
    AuditId bigint IDENTITY(1,1) NOT NULL,
    CustomerId int NOT NULL CONSTRAINT FK_AuditLog_Customers REFERENCES dbo.Customers (CustomerId),
    LoggedAt datetime2(3) NOT NULL,
    Action varchar(20) NOT NULL,
    Note nvarchar(200) NULL
); -- heap, FK column not indexed
CREATE NONCLUSTERED INDEX IX_Orders_Customer_Dup ON sales.Orders (CustomerId, OrderDate DESC); -- same keys as IX_Orders_Customer
GO
CREATE FUNCTION dbo.fn_AgeDays (@d date)
RETURNS int
AS
BEGIN
    RETURN DATEDIFF(day, @d, SYSDATETIME()); -- SYSDATETIME() prevents scalar UDF inlining
END
GO
CREATE PROCEDURE sales.usp_CustomerReport
    @Code nvarchar(10),
    @Year int
AS
BEGIN
    DECLARE @recent TABLE (OrderId int PRIMARY KEY, AgeDays int);
    DECLARE @id int, @n int = 0;

    IF (SELECT COUNT(*) FROM dbo.Customers WHERE Code = @Code) > 0
    BEGIN
        INSERT @recent (OrderId, AgeDays)
        SELECT o.OrderId, dbo.fn_AgeDays(o.OrderDate)
        FROM sales.Orders o WITH (NOLOCK)
        JOIN dbo.Customers c ON c.CustomerId = o.CustomerId
        WHERE c.Code = @Code AND YEAR(o.OrderDate) = @Year;
    END

    DECLARE cur CURSOR FOR SELECT OrderId FROM @recent;
    OPEN cur;
    FETCH NEXT FROM cur INTO @id;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SET @n += 1;
        FETCH NEXT FROM cur INTO @id;
    END
    CLOSE cur;
    DEALLOCATE cur;

    SELECT * FROM dbo.AuditLog WHERE Note LIKE '%' + @Code + '%';
    SELECT r.OrderId, r.AgeDays, i.ProductId, i.Quantity
    FROM @recent r JOIN sales.OrderItems i ON i.OrderId = r.OrderId;
END
GO
SET NOCOUNT ON;
INSERT dbo.AuditLog (CustomerId, LoggedAt, Action, Note)
SELECT TOP (30000) ABS(CHECKSUM(NEWID())) % 2000 + 1, DATEADD(minute, -(ABS(CHECKSUM(NEWID())) % 500000), '2026-11-28'), 'view', CONCAT(N'note C', ABS(CHECKSUM(NEWID())) % 2000)
FROM sys.all_objects a CROSS JOIN sys.all_objects b;
GO
DECLARE @i int = 0, @code nvarchar(10);
WHILE @i < 15
BEGIN
    SET @code = CONCAT(N'C', @i * 113 % 2000 + 1);
    EXEC sales.usp_CustomerReport @Code = @code, @Year = 2026;
    SET @i += 1;
END
GO
EXEC sp_query_store_flush_db;
GO
