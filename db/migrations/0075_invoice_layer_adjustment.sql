-- 0075 price differences of FIFO items on supplier invoices (11, 7.2; 10, 4.3, 6.6; F-IMPL-137): the posting and the clearing roles write the layer adjustment that a cost adjustment of a FIFO item
-- creates in the same transaction as its COST_ADJUST movement, as the stock role already does for landed costs (0059). The movement itself needs no new grant: the insert of the movement is granted
-- on the whole table, and the new columns of a movement of a lot or a cost warehouse are part of it.
grant insert on core.stock_layer_adjustment to cmd_post, cmd_clearing;

insert into platform.schema_migration (version, description)
values ('0075', 'invoice price differences: layer adjustment grants')
on conflict (version) do nothing;
