-- What each shop sold of each item in a day, with refunds taken off. It is added to as sales are saved,
-- so reports don't have to read every sale. Refunds head office couldn't accept are not in it.
create table dbo.daily_items
(
    store       varchar(10)    not null,
    trading_day date           not null,
    barcode     varchar(20)    not null,
    quantity    bigint         not null,
    amount      decimal(19, 2) not null,
    constraint pk_daily_items primary key (store, trading_day, barcode) with (data_compression = page)
);
