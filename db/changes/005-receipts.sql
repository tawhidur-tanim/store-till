-- The number printed on the receipt. Empty for sales from tills that haven't been updated yet.
alter table dbo.sales add receipt int null;
alter table dbo.refund_exceptions add receipt int null;

create type dbo.sale_rows_3 as table
(
    id          uniqueidentifier not null primary key,
    store       varchar(10)      not null,
    till        int              not null,
    trading_day date             not null,
    sold_at     datetime2(3)     not null,
    payment     varchar(10)      not null,
    total       decimal(9, 2)    not null,
    sold_by     int              null,
    receipt     int              null
);
