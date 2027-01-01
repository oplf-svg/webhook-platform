-- wrong: says sold out when nobody knows the item
-- noticed by: quick steps:test_stock_5_an_item storm
with taken as (
  update stock
     set pieces = pieces - case when pieces >= @quantity then @quantity else 0 end
   where shop = @shop and sku = @sku
  returning case when new.pieces < old.pieces then 'accepted' when old.pieces > 0 then 'not_enough' else 'sold_out' end as verdict,
            case when new.pieces = old.pieces then nullif(old.pieces, 0) end as offered
)
select verdict, offered from taken
union all
select 'sold_out', null where not exists (select from taken)
