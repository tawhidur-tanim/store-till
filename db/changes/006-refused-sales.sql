-- Sales that were refused, so support can see why. The till keeps the sale itself.
create table dbo.refused_sales
(
    store       varchar(10)      not null,
    till        int              not null,
    id          uniqueidentifier not null,
    receipt     int              null,
    trading_day date             not null,
    total       decimal(9, 2)    null,
    reason      nvarchar(200)    not null,
    refused_at  datetime2(3)     not null constraint df_refused_sales_refused_at default sysutcdatetime(),
    constraint pk_refused_sales primary key (store, till, id)
);
