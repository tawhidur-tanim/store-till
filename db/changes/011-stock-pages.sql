-- The stock pages look up who did a shop's counts.
create index ix_stock_counts_store on dbo.stock_counts (store) include (who, saved_at);
