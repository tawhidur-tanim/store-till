-- Seconds the till's clock was ahead of head office's when it last reported. Below zero means behind.
alter table dbo.tills add clock_ahead int null;
