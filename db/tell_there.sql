-- Whether there is a table to look at, for a program that tells nobody.
select case when to_regclass('outbox') is null then false else has_table_privilege('outbox', 'select') end
