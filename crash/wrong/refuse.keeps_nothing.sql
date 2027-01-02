-- wrong: does not keep the refused order
-- noticed by: quick steps:test_stock_3_sent storm
update stock set pieces = pieces where shop = @shop and sku = @sku
