-- The newest runs of one repository that it started itself, for the page "live". Only these columns, nothing that a delivery brought as text but
-- the name of the workflow.
--
-- @repository text
select run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at
  from runs
 where repository = @repository and not from_fork
 order by created_at desc, run_id desc
 limit 50
