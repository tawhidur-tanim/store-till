-- Who did the last count, so the stock pages don't have to search the counts for it.
alter table dbo.stock add counted_by nvarchar(256) null;

-- In exec, as the column doesn't exist yet when this script is compiled.
exec (N'
update s
set counted_by = (select top 1 c.who
                  from dbo.stock_counts as c
                  join dbo.stock_count_lines as l on l.form_id = c.form_id
                  where c.store = s.store and l.barcode = s.barcode and l.counted_at = s.counted_at
                  order by c.saved_at desc)
from dbo.stock as s;
');
