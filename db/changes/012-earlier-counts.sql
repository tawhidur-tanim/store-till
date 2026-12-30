-- Counting a till again moves the count before it here.
create table dbo.earlier_counts
(
    store       varchar(10)   not null,
    trading_day date          not null,
    till        int           not null,
    counted     decimal(9, 2) not null,
    counted_by  nvarchar(100) not null,
    counted_at  datetime2(3)  not null,
    index cix_earlier_counts clustered (store, trading_day, till)
);
