-- The runs of the workflows that GitHub tells about, one row each, as far as they have come. What the page "live" reads.

create table runs (
  repository text        not null,
  run_id     bigint      not null check (run_id > 0),
  attempt    integer     not null check (attempt between 1 and 1000),
  workflow   text        not null check (length(workflow) between 1 and 100),
  event      text        not null check (event ~ '^[a-z_]{1,40}$'),
  status     text        not null check (status in ('requested', 'queued', 'pending', 'waiting', 'in_progress', 'completed')),
  conclusion text        check (conclusion in ('success', 'failure', 'neutral', 'cancelled', 'skipped', 'timed_out', 'action_required', 'stale', 'startup_failure')),
  created_at timestamptz not null,
  started_at timestamptz,
  updated_at timestamptz not null,
  -- The delivery that brought what stands here.
  feed       text        not null,
  event_id   text        not null,
  -- How many deliveries of this run were worked on. Each delivery once, so this is the number of different deliveries: one
  -- that was worked on twice would show here, as a total does for orders.
  seen       bigint      not null default 1 check (seen >= 1),
  -- Started by a pull request from a fork, which brings its own workflow files and names. Kept, never shown.
  from_fork  boolean     not null,
  primary key (repository, run_id),
  -- Not a foreign key to the inbox: the tests empty the inbox, and a run is shown however long its delivery is kept.
  constraint over_when_it_has_an_end check ((status = 'completed') = (conclusion is not null))
);

-- What the page asks for: the newest of one repository.
create index runs_newest on runs (repository, created_at desc, run_id desc);
