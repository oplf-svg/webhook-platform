-- wrong: takes what came last, also an older state
-- noticed by: quick steps:test_github_1
insert into runs as r (repository, run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at, feed, event_id, from_fork)
values (@repository, @run_id, @attempt, @workflow, @event, @status, @conclusion, @created_at, @started_at, @updated_at, @feed, @event_id, @from_fork)
on conflict (repository, run_id) do update
   set seen = r.seen + 1,
       attempt    = excluded.attempt,
       workflow   = excluded.workflow,
       event      = excluded.event,
       status     = excluded.status,
       conclusion = excluded.conclusion,
       created_at = excluded.created_at,
       started_at = excluded.started_at,
       updated_at = excluded.updated_at,
       feed       = excluded.feed,
       event_id   = excluded.event_id
