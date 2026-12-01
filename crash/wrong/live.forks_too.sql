-- wrong: shows the runs of pull requests from forks, with the names they chose
-- noticed by: quick
select run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at
  from runs
 where repository = @repository
 order by created_at desc, run_id desc
 limit 50
