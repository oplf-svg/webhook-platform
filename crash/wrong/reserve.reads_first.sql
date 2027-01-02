-- wrong: reads the pieces and then writes what it has read
-- noticed by: quick
with seen as (select pieces from stock where shop = @shop and sku = @sku),
taken as (
  update stock s set pieces = seen.pieces - @quantity from seen
   where s.shop = @shop and s.sku = @sku and seen.pieces >= @quantity
  returning 1
)
select case when exists (select from taken) then 'accepted' when pieces > 0 then 'not_enough' else 'sold_out' end,
       case when not exists (select from taken) then nullif(pieces, 0) end
  from seen
