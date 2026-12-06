-- wrong: does not see a delivery about a run that is not there
-- noticed by: quick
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
  left join stored on stored.repository = runs.repository and stored.run_id = runs.run_id
