-- The claim `once`, counted: for each run, `seen` (how many different deliveries were worked on into it, db/run.sql) against
-- the deliveries of GitHub's feeds that are done and are about that run. The worker marks a delivery done in the transaction
-- that applies it, so the two can differ only if a delivery was worked on twice or was lost. One statement, one snapshot.
-- Read by the job `once`, as the role that may read only inbox (feed, state, body) and runs (repository, run_id, seen).
--
-- Three numbers, never a run or a delivery: runs, runs whose seen is the number of their done deliveries, and mismatches (a run
-- that differs, or done deliveries about a run that is not there).
with done as (
  select convert_from(body, 'UTF8')::jsonb as body
    from inbox
   where feed like 'github-%' and state = 'done'
),
stored as (
  select body #>> '{repository,full_name}' as repository, (body #>> '{workflow_run,id}')::bigint as run_id, count(*) as deliveries
    from done
   where body ? 'workflow_run'
   group by 1, 2
)
select count(runs.run_id),
       count(*) filter (where runs.run_id is not null and runs.seen = coalesce(stored.deliveries, 0)),
       count(*) filter (where runs.run_id is null or runs.seen <> coalesce(stored.deliveries, 0))
  from runs
  full join stored on stored.repository = runs.repository and stored.run_id = runs.run_id
