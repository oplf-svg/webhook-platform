-- What a shop has of each item, counted in pieces. One row for each shop and item.
create table stock (
  shop   text    not null,
  sku    text    not null,
  -- The last line of defence. Whatever a program does, nobody sells what is not there.
  pieces integer not null constraint never_less_than_nothing check (pieces >= 0),
  primary key (shop, sku)
);

alter table orders
  -- An order that was refused is an order too: it has been decided. One that is written without a verdict counts as accepted,
  -- as every order did before there was a stock.
  add column verdict    text not null default 'accepted' constraint a_known_verdict check (verdict in ('accepted', 'not_enough', 'sold_out')),
  -- How many pieces were there when it was refused as not_enough. Nothing is held for it.
  add column offered    integer,
  -- The refused order of the same shop and channel that this one answers, if it is an answer.
  add column instead_of text,
  -- An offer is less than what was wanted, never nothing, and only an order refused as not_enough has one.
  add constraint an_offer_is_less_than_wanted
    check ((verdict = 'not_enough') = (offered is not null) and (offered is null or offered between 1 and quantity - 1));
