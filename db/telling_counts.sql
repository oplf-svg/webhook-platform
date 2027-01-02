-- Per feed: what waits and has no receiver in this program (@known are those that have one), and what is set aside. Told rows
-- are not read.
select feed, state, count(*) from outbox where state = 'waiting' and feed <> all(@known) group by feed, state
union all
select feed, state, count(*) from outbox where state = 'aside' group by feed, state
order by 1, 2
