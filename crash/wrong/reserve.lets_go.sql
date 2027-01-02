-- wrong: does not hold what it refuses
-- noticed by: quick
with taken as (
  update stock set pieces = pieces - @quantity
   where shop = @shop and sku = @sku and pieces >= @quantity
  returning 1
)
select case when exists (select from taken) then 'accepted' when pieces > 0 then 'not_enough' else 'sold_out' end,
       case when not exists (select from taken) then nullif(pieces, 0) end
  from stock where shop = @shop and sku = @sku
