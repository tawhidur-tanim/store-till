-- How stock is worked out, and the order things are locked in, are in docs/spec.md under Stock.
-- One row for each shop and item that has been counted: the last count and everything after it.
-- No row means not counted yet. Below zero is allowed, as a till never refuses a sale.
create table dbo.stock
(
    store      varchar(10)  not null,
    barcode    varchar(20)  not null,
    quantity   bigint       not null,
    counted_at datetime2(3) not null,
    constraint pk_stock primary key (store, barcode)
);

-- The id comes from the form, so sending it twice does nothing.
create table dbo.stock_counts
(
    form_id  uniqueidentifier not null constraint pk_stock_counts primary key,
    store    varchar(10)      not null,
    who      nvarchar(256)    not null,
    saved_at datetime2(3)     not null constraint df_stock_counts_saved_at default sysutcdatetime()
);

create table dbo.stock_count_lines
(
    form_id    uniqueidentifier not null constraint fk_stock_count_lines references dbo.stock_counts (form_id),
    barcode    varchar(20)      not null,
    quantity   int              not null constraint ck_stock_count_lines_quantity check (quantity >= 0),
    counted_at datetime2(3)     not null,
    constraint pk_stock_count_lines primary key (form_id, barcode)
);

create table dbo.deliveries
(
    form_id    uniqueidentifier not null constraint pk_deliveries primary key,
    store      varchar(10)      not null,
    note       nvarchar(50)     not null,
    arrived_at datetime2(3)     not null,
    who        nvarchar(256)    not null,
    saved_at   datetime2(3)     not null constraint df_deliveries_saved_at default sysutcdatetime(),
    constraint uq_deliveries_note unique (store, note)
);

create table dbo.delivery_lines
(
    form_id  uniqueidentifier not null constraint fk_delivery_lines references dbo.deliveries (form_id),
    barcode  varchar(20)      not null,
    quantity int              not null constraint ck_delivery_lines_quantity check (quantity > 0),
    constraint pk_delivery_lines primary key (form_id, barcode)
);

-- On a refund: 1 back on the shelf, 0 damaged. Empty for sales, and for tills that don't ask yet.
alter table dbo.sales add restock bit null;
alter table dbo.refund_exceptions add restock bit null;

-- What was on a refund that couldn't be accepted, so the shop knows what to count again.
create table dbo.refund_exception_lines
(
    id          uniqueidentifier not null constraint fk_refund_exception_lines references dbo.refund_exceptions (id) on delete cascade,
    line_number int              not null,
    barcode     varchar(20)      not null,
    quantity    int              not null,
    constraint pk_refund_exception_lines primary key (id, line_number)
);
