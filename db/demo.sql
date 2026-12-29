-- One made-up day for store 0116, till 1. Does nothing if that till already has sales today.
-- The £28.00 cash sale was really paid by card, so the till is short.
-- Before 16:32 every time is moved back, so that no sale is in the future.
set nocount on;

declare @now datetime2(0) = sysutcdatetime() at time zone 'UTC' at time zone 'GMT Standard Time';
declare @today date = @now;
declare @back int = datediff(minute, '16:32', cast(@now as time));
if @back > 0 set @back = 0;

if not exists (select 1 from dbo.sales where store = '0116' and till = 1 and trading_day = @today)
begin
    declare @day table (id uniqueidentifier default newid(), sold time(0), payment varchar(10), barcode varchar(20), quantity int, refund_of time(0));

    insert into @day (sold, payment, barcode, quantity, refund_of)
    values ('09:06', 'Card', '5000000000017', 2, null),
           ('09:21', 'Cash', '5000000000048', 1, null),
           ('09:47', 'Card', '5000000000055', 4, null),
           ('10:03', 'Cash', '5000000000055', 2, null),
           ('10:18', 'Card', '5000000000024', 1, null),
           ('10:52', 'Card', '5000000000031', 1, null),
           ('11:15', 'Cash', '5000000000017', 1, null),
           ('11:34', 'Card', '5000000000024', 2, null),
           ('12:02', 'Cash', '5000000000031', 1, null),
           ('12:09', 'Card', '5000000000048', 3, null),
           ('12:41', 'Cash', '5000000000017', 3, null),
           ('13:05', 'Card', '5000000000055', 1, null),
           ('13:26', 'Card', '5000000000024', -1, '10:18'),
           ('14:12', 'Cash', '5000000000024', 1, null),
           ('14:38', 'Cash', '5000000000048', 2, null),
           ('15:20', 'Card', '5000000000031', 2, null),
           ('15:55', 'Cash', '5000000000055', 1, null),
           ('16:31', 'Card', '5000000000017', 1, null);

    begin transaction;

    insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, refund_of)
    select d.id, '0116', 1, @today,
           cast(dateadd(minute,
                        -- Not back past midnight, so the sales stay on today.
                        case when datediff(minute, '00:00', d.sold) + @back > 0 then datediff(minute, '00:00', d.sold) + @back else 0 end,
                        cast(@today as datetime2(0)))
                at time zone 'GMT Standard Time' at time zone 'UTC' as datetime2(3)),
           d.payment, d.quantity * p.price, original.id
    from @day as d
    join dbo.products as p on p.barcode = d.barcode
    left join @day as original on original.sold = d.refund_of;

    insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price)
    select @today, d.id, 1, d.barcode, p.name, d.quantity, p.price
    from @day as d
    join dbo.products as p on p.barcode = d.barcode;

    commit;
end

select sum(case when payment = 'Cash' then total else 0 end) as cash_expected
from dbo.sales
where store = '0116' and till = 1 and trading_day = @today;
