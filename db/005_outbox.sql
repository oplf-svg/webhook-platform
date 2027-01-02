-- What has to be told about a verdict. A row is to be written in the transaction of the verdict, so that nothing is told that
-- did not happen.
create table outbox (
  -- The id of the telling. It is the same at each try, so that the receiver knows a repeat.
  id       uuid        primary key default gen_random_uuid(),
  feed     text        not null,
  shop     text        not null,
  event_id text        not null,
  number   text        not null,
  -- The bytes that are signed and sent, made once.
  body     bytea       not null constraint a_short_telling check (octet_length(body) between 1 and 2048),
  made_at  timestamptz not null default now(),
  state    text        not null default 'waiting' constraint a_known_state_of_a_telling check (state in ('waiting', 'told', 'aside')),
  -- How often a sender has started on it.
  attempts integer     not null default 0 constraint never_less_than_no_try check (attempts >= 0),
  -- While it waits: not before this moment. While a sender has it: when the sender's time ends.
  due_at   timestamptz not null default now(),
  -- Which sender has it.
  token    uuid,
  -- Why it waits again, or why it is set aside for a person.
  reason   text,
  told_at  timestamptz,
  -- When it was set aside.
  aside_at timestamptz,
  constraint a_token_only_while_it_waits check (token is null or state = 'waiting'),
  constraint a_telling_set_aside_has_a_reason check (state <> 'aside' or reason is not null),
  constraint told_has_its_moment check ((state = 'told') = (told_at is not null)),
  constraint set_aside_has_its_moment check ((state = 'aside') = (aside_at is not null))
);

-- There is no unique or foreign key on the event or the order on purpose: it would be a second safety net that hides a wrong
-- inbox.
-- For the sender, which takes what is due of one feed (take_telling.sql).
create index outbox_due on outbox (feed, due_at) where state = 'waiting';
-- For the sender too, which first sets aside what has no try left (tell_aside.sql).
create index outbox_tries on outbox (feed, attempts) where state = 'waiting';
-- For whoever asks what was told of one event.
create index outbox_of_event on outbox (feed, event_id);
-- For counting what waits for a person (telling_counts.sql), without reading the rows that are told, which are kept.
create index outbox_aside on outbox (feed) where state = 'aside';
