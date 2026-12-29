-- The sales report adds up refunds, which the daily totals have already taken off. They are few, so this stays small.
create index ix_sales_refunds on dbo.sales (trading_day, store) include (total) where refund_of is not null;
