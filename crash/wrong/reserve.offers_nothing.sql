-- wrong: offers nothing as if it was something
-- noticed by: quick
update stock
   set pieces = pieces - case when pieces >= @quantity then @quantity else 0 end
 where shop = @shop and sku = @sku
returning case when new.pieces < old.pieces then 'accepted' else 'not_enough' end,
          case when new.pieces = old.pieces then old.pieces end
