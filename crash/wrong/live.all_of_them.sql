-- wrong: all of them, not only the newest fifty
-- noticed by: quick
select run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at
  from runs
 where repository = @repository and not from_fork
 order by created_at desc, run_id desc
