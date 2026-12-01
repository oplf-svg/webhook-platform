-- wrong: the oldest come first
-- noticed by: quick
select run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at
  from runs
 where repository = @repository and not from_fork
 order by created_at, run_id
 limit 50
