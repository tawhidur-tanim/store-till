-- Safe to run more than once.
if object_id('dbo.products') is null
create table dbo.products
(
    barcode varchar(20)   not null constraint pk_products primary key,
    name    nvarchar(100) not null,
    price   decimal(9, 2) not null constraint ck_products_price check (price >= 0)
);

-- The till creates the id. The primary key stops a sale being stored twice.
-- A refund is a row with refund_of set. Its quantities and total are negative.
if object_id('dbo.sales') is null
create table dbo.sales
(
    id          uniqueidentifier not null constraint pk_sales primary key nonclustered,
    store       varchar(10)      not null,
    till        int              not null,
    trading_day date             not null,
    sold_at     datetime2(3)     not null,
    payment     varchar(10)      not null constraint ck_sales_payment check (payment in ('Cash', 'Card')),
    total       decimal(9, 2)    not null,
    refund_of   uniqueidentifier null constraint fk_sales_refund_of references dbo.sales (id),
    received_at datetime2(3)     not null constraint df_sales_received_at default sysutcdatetime(),
    -- The day comes first, so new sales go to the end of the table and one day's rows sit together.
    index cix_sales clustered (trading_day, store, till) with (data_compression = page),
    index ix_sales_refund_of (refund_of) where refund_of is not null
);

if object_id('dbo.sale_lines') is null
create table dbo.sale_lines
(
    trading_day date             not null,
    sale_id     uniqueidentifier not null constraint fk_sale_lines_sales references dbo.sales (id),
    line_number int              not null,
    barcode     varchar(20)      not null,
    name        nvarchar(100)    not null,
    quantity    int              not null constraint ck_sale_lines_quantity check (quantity <> 0),
    unit_price  decimal(9, 2)    not null,
    -- Ids are random, so without the day new lines would be written all over the table.
    constraint pk_sale_lines primary key (trading_day, sale_id, line_number) with (data_compression = page)
);

-- Refunds a till paid out that head office could not accept. The money is gone, so they still count in the cash.
if object_id('dbo.refund_exceptions') is null
create table dbo.refund_exceptions
(
    id          uniqueidentifier not null constraint pk_refund_exceptions primary key nonclustered,
    store       varchar(10)      not null,
    till        int              not null,
    trading_day date             not null,
    sold_at     datetime2(3)     not null,
    payment     varchar(10)      not null,
    total       decimal(9, 2)    not null,
    refund_of   uniqueidentifier not null,
    reason      nvarchar(200)    not null,
    received_at datetime2(3)     not null constraint df_refund_exceptions_received_at default sysutcdatetime(),
    index cix_refund_exceptions clustered (trading_day, store, till)
);

if object_id('dbo.cash_counts') is null
create table dbo.cash_counts
(
    store       varchar(10)   not null,
    trading_day date          not null,
    till        int           not null,
    counted     decimal(9, 2) not null constraint ck_cash_counts_counted check (counted >= 0),
    counted_by  nvarchar(100) not null,
    counted_at  datetime2(3)  not null constraint df_cash_counts_counted_at default sysutcdatetime(),
    constraint pk_cash_counts primary key (store, trading_day, till)
);

-- One request carries many sales, so they are passed as tables.
if type_id('dbo.sale_rows') is null
create type dbo.sale_rows as table
(
    id          uniqueidentifier not null primary key,
    store       varchar(10)      not null,
    till        int              not null,
    trading_day date             not null,
    sold_at     datetime2(3)     not null,
    payment     varchar(10)      not null,
    total       decimal(9, 2)    not null
);

if type_id('dbo.sale_line_rows') is null
create type dbo.sale_line_rows as table
(
    sale_id     uniqueidentifier not null,
    line_number int              not null,
    barcode     varchar(20)      not null,
    name        nvarchar(100)    not null,
    quantity    int              not null,
    unit_price  decimal(9, 2)    not null,
    primary key (sale_id, line_number)
);

if not exists (select 1 from dbo.products)
insert into dbo.products (barcode, name, price)
values ('5000000000017', N'White T-shirt', 8.00),
       ('5000000000024', N'Slim jeans', 28.00),
       ('5000000000031', N'Wool scarf', 14.50),
       ('5000000000048', N'Ankle socks, 5 pack', 7.99),
       ('5000000000055', N'Bath towel', 12.00);
