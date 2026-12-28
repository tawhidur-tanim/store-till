-- Every till has its own key. Support gives the shop a code, and the till swaps it for the key, once.
-- Only hashes of the key and the code are kept here.
create table dbo.tills
(
    id              int identity  not null constraint pk_tills primary key,
    store           varchar(10)   not null,
    till            int           not null,
    key_hash        binary(32)    null,
    code_hash       binary(32)    null,
    code_expires_at datetime2(3)  null,
    blocked_at      datetime2(3)  null,
    last_seen_at    datetime2(3)  null,
    version         varchar(20)   null,
    waiting         int           not null constraint df_tills_waiting default 0,
    refused         int           not null constraint df_tills_refused default 0,
    constraint uq_tills_store_till unique (store, till),
    index ix_tills_code unique (code_hash) where code_hash is not null
);
