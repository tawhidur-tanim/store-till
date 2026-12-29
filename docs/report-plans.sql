-- The sales report's best sellers for one shop over 30 days, written three ways.
-- Run it on the load tool's database with the actual execution plan switched on (Ctrl+M in Management Studio).
set nocount on;
set statistics io on;

declare @store varchar(10) = '0250', @from date = '2026-11-25', @to date = '2026-12-24';

-- 1. Every sale. The index starts with the day, so this reads every shop's sales for all 30 days.
select top 10 l.barcode, sum(l.quantity) as quantity, sum(l.quantity * l.unit_price) as amount
from dbo.sales as s
join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
where s.store = @store and s.trading_day between @from and @to
group by l.barcode
order by amount desc, barcode
option (recompile);

-- 2. One day at a time, so each search goes straight to the shop. The lines still take 12,000 searches.
select top 10 l.barcode, sum(l.quantity) as quantity, sum(l.quantity * l.unit_price) as amount
from (select top (datediff(day, @from, @to) + 1) dateadd(day, row_number() over (order by object_id) - 1, @from) as trading_day
      from sys.all_objects) as d
cross apply (select id, trading_day from dbo.sales where trading_day = cast(d.trading_day as date) and store = @store) as s
join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
group by l.barcode
order by amount desc, barcode
option (recompile);

-- 3. The daily totals, which start with the shop. This is what the report uses.
select top 10 barcode, sum(quantity) as quantity, sum(amount) as amount
from dbo.daily_items
where store = @store and trading_day between @from and @to
group by barcode
order by amount desc, barcode
option (recompile);
