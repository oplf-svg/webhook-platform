-- wrong: shows the runs of every repository
-- noticed by: quick
select run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at
  from runs
 where @repository is not null and not from_fork
 order by created_at desc, run_id desc
 limit 50
