-- wrong: reads the runs of every repository
-- noticed by: quick
select run_id, attempt, status
  from runs
 where $1::text is not null
