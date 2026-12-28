-- People who use the tills. Each till keeps a copy of its own store's list, so PINs work offline.
create table dbo.shop_staff
(
    store      varchar(10)   not null,
    number     int           not null,
    name       nvarchar(100) not null,
    manager    bit           not null,
    pin_hash   varchar(100)  not null,
    added_by   nvarchar(256) not null,
    left_at    datetime2(3)  null,
    removed_by nvarchar(256) null,
    constraint pk_shop_staff primary key (store, number)
);

-- Empty for sales from tills that haven't been updated yet.
alter table dbo.sales add sold_by int null, approved_by int null;
alter table dbo.refund_exceptions add sold_by int null, approved_by int null;

-- A new type, because the API that is still running uses the old one.
create type dbo.sale_rows_2 as table
(
    id          uniqueidentifier not null primary key,
    store       varchar(10)      not null,
    till        int              not null,
    trading_day date             not null,
    sold_at     datetime2(3)     not null,
    payment     varchar(10)      not null,
    total       decimal(9, 2)    not null,
    sold_by     int              null
);
