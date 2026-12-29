-- One made-up day for store 0116, till 1. Does nothing if that till already has sales today.
-- The £28.00 cash sale was really paid by card, so the till is short.
-- Before 16:32 every time is moved back, so that no sale is in the future.
-- Receipts are numbered from 1001, so they don't clash with the till's own, which start at 1.
-- The shop's stock was counted yesterday evening and scarves arrived after that, so bath towels are running low.
set nocount on;

declare @now datetime2(0) = sysutcdatetime() at time zone 'UTC' at time zone 'GMT Standard Time';
declare @today date = @now;
declare @back int = datediff(minute, '16:32', cast(@now as time));
if @back > 0 set @back = 0;

-- More to sell than the five the database starts with, so the till looks like a shop's.
insert into dbo.products (barcode, name, price)
select n.barcode, n.name, n.price
from (values ('5000000001002', N'Black hoodie', 22.00), ('5000000001019', N'Canvas tote bag', 6.00), ('5000000001026', N'Cotton cushion', 9.00),
      ('5000000001033', N'Denim jacket', 35.00), ('5000000001040', N'Double duvet set', 30.00), ('5000000001057', N'Grey jumper', 20.00),
      ('5000000001064', N'Leather belt', 14.00), ('5000000001071', N'Linen shirt', 18.00), ('5000000001088', N'Navy coat', 55.00),
      ('5000000001095', N'Rain jacket', 40.00), ('5000000001101', N'Red beanie hat', 7.00), ('5000000001118', N'Running trainers', 45.00),
      ('5000000001125', N'Striped pyjamas', 16.00), ('5000000001132', N'Summer dress', 25.00), ('5000000001149', N'Winter gloves', 10.00)) as n (barcode, name, price)
where not exists (select 1 from dbo.products as p where p.barcode = n.barcode);

-- Sales are by the first cashier, and refunds are approved by the first manager.
declare @cashier int = (select top 1 number from dbo.shop_staff where store = '0116' and left_at is null order by manager, number);
declare @manager int = (select top 1 number from dbo.shop_staff where store = '0116' and left_at is null and manager = 1 order by number);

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

    insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt, restock)
    select d.id, '0116', 1, @today,
           cast(dateadd(minute,
                        -- Not back past midnight, so the sales stay on today.
                        case when datediff(minute, '00:00', d.sold) + @back > 0 then datediff(minute, '00:00', d.sold) + @back else 0 end,
                        cast(@today as datetime2(0)))
                at time zone 'GMT Standard Time' at time zone 'UTC' as datetime2(3)),
           d.payment, d.quantity * p.price, original.id,
           @cashier, case when d.refund_of is not null then @manager end, 1000 + row_number() over (order by d.sold),
           -- Refunded items went back on the shelf.
           case when d.refund_of is not null then 1 end
    from @day as d
    join dbo.products as p on p.barcode = d.barcode
    left join @day as original on original.sold = d.refund_of;

    insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price)
    select @today, d.id, 1, d.barcode, p.name, d.quantity, p.price
    from @day as d
    join dbo.products as p on p.barcode = d.barcode;

    merge dbo.daily_items with (holdlock) as t
    using (select d.barcode, sum(cast(d.quantity as bigint)) as quantity, sum(d.quantity * p.price) as amount
           from @day as d
           join dbo.products as p on p.barcode = d.barcode
           group by d.barcode) as sold
    on t.store = '0116' and t.trading_day = @today and t.barcode = sold.barcode
    when matched then
        update set quantity += sold.quantity, amount += sold.amount
    when not matched then
        insert (store, trading_day, barcode, quantity, amount)
        values ('0116', @today, sold.barcode, sold.quantity, sold.amount);

    -- A shop that has counted before has the day's sales taken off its stock, as when a till sends them.
    update t
    set quantity -= sold.quantity
    from dbo.stock as t
    join (select d.barcode, sum(cast(d.quantity as bigint)) as quantity
          from @day as d
          join dbo.sales as s on s.trading_day = @today and s.id = d.id
          join dbo.stock as c on c.store = '0116' and c.barcode = d.barcode
          where s.sold_at > c.counted_at and s.received_at > c.counted_at
          group by d.barcode) as sold
      on t.store = '0116' and t.barcode = sold.barcode;

    commit;
end

if not exists (select 1 from dbo.stock where store = '0116')
begin
    declare @counted datetime2(3) = dateadd(hour, -6, cast(@today as datetime2(3))) at time zone 'GMT Standard Time' at time zone 'UTC';
    declare @arrived datetime2(3) = dateadd(hour, 1, @counted);
    declare @count uniqueidentifier = newid(), @delivery uniqueidentifier = newid();
    declare @shelf table (barcode varchar(20), counted int, delivered int);
    insert into @shelf
    values ('5000000000017', 40, 0), ('5000000000024', 25, 0), ('5000000000031', 6, 24), ('5000000000048', 30, 0), ('5000000000055', 10, 0);

    begin transaction;

    insert into dbo.stock_counts (form_id, store, who) values (@count, '0116', 'demo');
    insert into dbo.stock_count_lines (form_id, barcode, quantity, counted_at)
    select @count, barcode, counted, @counted from @shelf;

    insert into dbo.deliveries (form_id, store, note, arrived_at, who) values (@delivery, '0116', 'DN-1001', @arrived, 'demo');
    insert into dbo.delivery_lines (form_id, barcode, quantity)
    select @delivery, barcode, delivered from @shelf where delivered > 0;

    -- What has been delivered since the count is added, whoever booked it in, and what has sold since is taken off.
    insert into dbo.stock (store, barcode, quantity, counted_at)
    select '0116', x.barcode,
           x.counted
           + coalesce((select sum(l.quantity)
                       from dbo.deliveries as d
                       join dbo.delivery_lines as l on l.form_id = d.form_id
                       where d.store = '0116' and d.arrived_at > @counted and l.barcode = x.barcode), 0)
           - coalesce((select sum(l.quantity)
                       from dbo.sales as s
                       join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
                       where s.store = '0116' and s.trading_day >= cast(@counted as date) and s.sold_at > @counted
                             and (s.refund_of is null or s.restock = 1) and l.barcode = x.barcode), 0),
           @counted
    from @shelf as x;

    commit;
end

select sum(case when payment = 'Cash' then total else 0 end) as cash_expected
from dbo.sales
where store = '0116' and till = 1 and trading_day = @today;
