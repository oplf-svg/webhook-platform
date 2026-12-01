-- What one delivery of GitHub says about a run. It only ever moves forward: a later attempt, a later moment, or a later
-- state at the same moment. GitHub signs only the body, so a body that somebody recorded can be sent again under a new id at
-- any time; then it is counted as seen, and changes nothing else. Changes one row, always.
--
-- @repository text, @run_id bigint, @attempt integer, @workflow text, @event text, @status text, @conclusion text (or null),
-- @created_at, @started_at (or null), @updated_at timestamptz, @feed text, @event_id text, @from_fork boolean (only when it is new)
--
-- Newer means: a later attempt; or the same attempt at a later moment; or at the same moment, "completed" after "in_progress"
-- after any of the states before it. The same condition stands at each column, so that all of them move together.
insert into runs as r (repository, run_id, attempt, workflow, event, status, conclusion, created_at, started_at, updated_at, feed, event_id, from_fork)
values (@repository, @run_id, @attempt, @workflow, @event, @status, @conclusion, @created_at, @started_at, @updated_at, @feed, @event_id, @from_fork)
on conflict (repository, run_id) do update
   set seen = r.seen + 1,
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
