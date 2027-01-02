-- wrong: offers what was there when it began
-- noticed by: quick
with seen as (select pieces from stock where shop = @shop and sku = @sku),
taken as (
  update stock
     set pieces = pieces - case when pieces >= @quantity then @quantity else 0 end
   where shop = @shop and sku = @sku
  returning new.pieces < old.pieces as is_taken, old.pieces as there
)
select case when is_taken then 'accepted' when there > 0 then 'not_enough' else 'sold_out' end,
       case when not is_taken and there > 0 then least(seen.pieces, @quantity - 1) end
  from taken, seen
