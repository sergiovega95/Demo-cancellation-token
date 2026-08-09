IF DB_ID('CancellationDemoDb') IS NULL
BEGIN
    CREATE DATABASE CancellationDemoDb;
END
GO

USE CancellationDemoDb;
GO

IF OBJECT_ID('dbo.PedidoDetalle', 'U') IS NOT NULL DROP TABLE dbo.PedidoDetalle;
IF OBJECT_ID('dbo.Pedidos', 'U') IS NOT NULL DROP TABLE dbo.Pedidos;
IF OBJECT_ID('dbo.Clientes', 'U') IS NOT NULL DROP TABLE dbo.Clientes;
GO

CREATE TABLE dbo.Clientes
(
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    RequestId       NVARCHAR(50)    NOT NULL,
    Nombre          NVARCHAR(200)   NOT NULL,
    FechaCreacion   DATETIME2       NOT NULL DEFAULT SYSDATETIME()
);
GO

CREATE TABLE dbo.Pedidos
(
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    RequestId       NVARCHAR(50)    NOT NULL,
    ClienteId       INT             NOT NULL REFERENCES dbo.Clientes(Id),
    Fecha           DATETIME2       NOT NULL DEFAULT SYSDATETIME()
);
GO

CREATE TABLE dbo.PedidoDetalle
(
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    RequestId       NVARCHAR(50)    NOT NULL,
    PedidoId        INT             NOT NULL REFERENCES dbo.Pedidos(Id),
    Producto        NVARCHAR(200)   NOT NULL,
    Cantidad        INT             NOT NULL
);
GO

CREATE INDEX IX_Clientes_RequestId ON dbo.Clientes(RequestId);
CREATE INDEX IX_Pedidos_RequestId ON dbo.Pedidos(RequestId);
CREATE INDEX IX_PedidoDetalle_RequestId ON dbo.PedidoDetalle(RequestId);
GO
