-- So the stock pages can read one shop's sales from a date on.
create index ix_sales_store on dbo.sales (store, trading_day)
    include (id, sold_at, received_at, refund_of, restock) with (data_compression = page);
