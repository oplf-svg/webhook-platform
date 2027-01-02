-- A transaction can name the shop that it works for, for itself only: set_config('platform.shop', <shop>, true).
--
-- While a shop is named, these four tables show only its rows: no other shop's row can be read, changed or removed, and none
-- can be written, also when a statement forgets to ask for the shop. The owner of the tables is held too (force).
-- This guards against our own mistakes, not against someone who can run their own SQL: they could name another shop.
--
-- While none is named, everything is there, so that a program that names no shop runs as it did before this file.
--
-- "coalesce ... ''": after a transaction that named a shop, the same connection reads an empty text and not nothing.

alter table orders enable row level security;
alter table orders force row level security;
create policy of_the_named_shop on orders
  using (coalesce(current_setting('platform.shop', true), '') in ('', shop));

alter table totals enable row level security;
alter table totals force row level security;
create policy of_the_named_shop on totals
  using (coalesce(current_setting('platform.shop', true), '') in ('', shop));

alter table stock enable row level security;
alter table stock force row level security;
create policy of_the_named_shop on stock
  using (coalesce(current_setting('platform.shop', true), '') in ('', shop));

alter table outbox enable row level security;
alter table outbox force row level security;
create policy of_the_named_shop on outbox
  using (coalesce(current_setting('platform.shop', true), '') in ('', shop));
