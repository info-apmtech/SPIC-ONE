-- Step 1: empty the upload and master tables in the TEST database before importing the live data.
-- It refuses to run anywhere except localspic.
-- CASCADE also empties other test tables that depend on these (budgets, welfare applications, ports and so on).
DO $$
BEGIN
    IF current_database() <> 'localspic' THEN
        RAISE EXCEPTION 'Stopped: this is "%", not localspic.', current_database();
    END IF;

    TRUNCATE
        "Zones", "States", "Districts", "SubDistricts", "Regions", "Headquarters",
        "Units", "ProductGroups", "Categories", "Products", "IfmsProducts",
        "DealerTypes", "DealershipNatures", "Companies", "Plants", "TxnTypes", "Statuses",
        "AckThroughs", "Warehouses", "DealerRegistrations", "IfmsDealers",
        "DptReports", "SalesCompanySales", "SalesAndReceipts", "SalesWholesalers",
        "WholesalerStockAsOnTodays", "StateGlobalStockReconciliations",
        "WarehouseDistrictGlobalStockReconciliations"
    CASCADE;
END $$;
