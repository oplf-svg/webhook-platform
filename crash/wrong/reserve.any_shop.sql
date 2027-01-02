-- wrong: takes the same item from every shop
-- noticed by: quick storm
with taken as (
  update stock
     set pieces = pieces - case when pieces >= @quantity then @quantity else 0 end
   where sku = @sku
  returning shop, case when new.pieces < old.pieces then 'accepted' when old.pieces > 0 then 'not_enough' else 'sold_out' end as verdict,
            case when new.pieces = old.pieces then nullif(old.pieces, 0) end as offered
)
select verdict, offered from taken where shop = @shop
