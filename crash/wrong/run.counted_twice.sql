-- wrong: counts a delivery twice when it moves the run forward
-- noticed by: quick steps:test_github_2
insert into runs as r (repository, run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at, feed, event_id, from_fork)
values (@repository, @run_id, @attempt, @workflow, @event, @status, @conclusion, @created_at, @started_at, @updated_at, @feed, @event_id, @from_fork)
on conflict (repository, run_id) do update
   set seen = r.seen + 1 + (excluded.updated_at > r.updated_at)::int,
       attempt    = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.attempt else r.attempt end,
       workflow   = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.workflow else r.workflow end,
       event      = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.event else r.event end,
       status     = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.status else r.status end,
       conclusion = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.conclusion else r.conclusion end,
       created_at = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.created_at else r.created_at end,
       started_at = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.started_at else r.started_at end,
       updated_at = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.updated_at else r.updated_at end,
       feed       = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.feed else r.feed end,
       event_id   = case when (excluded.attempt, excluded.updated_at, excluded.status = 'completed', excluded.status = 'in_progress')
                > (r.attempt, r.updated_at, r.status = 'completed', r.status = 'in_progress')
              then excluded.event_id else r.event_id end
