-- Adds live product data (export of 28-12-2026) that is missing in the local database.
-- Existing local rows are never changed or deleted. Rows are matched by name, not by Id.
-- Safe to run more than once. Contains live data: do not commit.
BEGIN;

DO $$
BEGIN
    IF current_database() NOT IN ('spicone', 'spicone_test') THEN
        RAISE EXCEPTION 'Stopped: "%" is not a local/test database.', current_database();
    END IF;
END $$;

-- Units
SELECT setval(pg_get_serial_sequence('"Units"', 'Id'), GREATEST((SELECT COALESCE(max("Id"), 0) FROM "Units"), 1));
INSERT INTO "Units" ("Name", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT v.name, v.active::boolean, v.created::timestamp, v.updated::timestamp, v.by_user
FROM (VALUES
('MT', 'True', '2026-04-21 16:02:17', '2026-04-21 16:02:17', 'current-user'),
('Ltr', 'True', '2026-04-21 16:02:23', '2026-04-21 16:02:23', 'current-user'),
('50 Kg Bag', 'True', '2026-08-06 09:19:26', '2026-08-06 09:19:26', '28d3bbe2-b332-4239-93e8-99380620b595'),
('45 Kg Bag', 'True', '2026-08-20 10:02:11', '2026-08-20 10:02:11', '28d3bbe2-b332-4239-93e8-99380620b595')
) AS v(name, active, created, updated, by_user)
WHERE NOT EXISTS (SELECT 1 FROM "Units" x WHERE upper(regexp_replace(trim(x."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.name), '\s+', ' ', 'g')));

-- ProductGroups
SELECT setval(pg_get_serial_sequence('"ProductGroups"', 'Id'), GREATEST((SELECT COALESCE(max("Id"), 0) FROM "ProductGroups"), 1));
INSERT INTO "ProductGroups" ("Name", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT v.name, v.active::boolean, v.created::timestamp, v.updated::timestamp, v.by_user
FROM (VALUES
('Fertilizer - Urea', 'True', '2026-06-22 11:28:18', '2026-06-22 12:46:43', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('NPK WS Mixture of Fertilizers', 'True', '2026-06-22 12:03:47', '2026-06-22 12:03:47', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bio Fertilizers - Solids', 'True', '2026-06-22 12:32:49', '2026-06-22 12:32:49', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Straight Fertilizers', 'True', '2026-06-22 12:33:04', '2026-06-22 12:33:04', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('WS Complex Fertilizers', 'True', '2026-06-22 12:33:15', '2026-06-22 12:33:15', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Spreading Agent-Liquid', 'True', '2026-06-22 12:33:23', '2026-06-22 12:33:23', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Liquid Fertilizer', 'True', '2026-06-22 12:33:31', '2026-06-22 12:33:31', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Beneficial Element Fertilizer - Liquid', 'True', '2026-06-22 12:33:39', '2026-06-22 12:33:39', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Beneficial Element Fertilizer', 'True', '2026-06-22 12:33:47', '2026-06-22 12:33:47', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bio Fertilizers - Liquid', 'True', '2026-06-22 12:33:54', '2026-06-22 12:43:11', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Organic Pesticides', 'True', '2026-06-22 12:34:09', '2026-06-22 12:34:09', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bio Stimulant - Granules', 'True', '2026-06-22 12:34:18', '2026-06-22 12:34:18', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bio Stimulant - Liquid', 'True', '2026-06-22 12:34:25', '2026-06-22 12:34:25', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Micro Nutrient - Liquid', 'True', '2026-06-22 12:34:33', '2026-06-22 12:34:33', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Micro Nutrient Fertilizers', 'True', '2026-06-22 12:34:41', '2026-06-22 12:34:41', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Nano Fertilizers', 'True', '2026-06-22 12:34:50', '2026-06-22 12:34:50', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Organic Fertilizers', 'True', '2026-06-22 12:34:59', '2026-06-22 12:34:59', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Non-edible de-oiled Cake Fertilizer', 'True', '2026-06-22 12:35:08', '2026-06-22 12:35:08', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('PGR – Liquid', 'True', '2026-06-22 12:35:17', '2026-06-22 12:35:17', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Sec. Nutrient Fertilizer', 'True', '2026-06-22 12:35:26', '2026-06-22 12:35:26', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Fortified Fertilizers', 'True', '2026-06-22 12:35:35', '2026-06-22 12:35:35', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Complex Fertilizer', 'True', '2026-06-22 12:35:45', '2026-06-22 12:35:45', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Fertilizer - Other Products', 'True', '2026-06-22 12:47:10', '2026-06-22 12:47:10', '56dddef2-bb00-44be-a9b4-0dbc493f4687')
) AS v(name, active, created, updated, by_user)
WHERE NOT EXISTS (SELECT 1 FROM "ProductGroups" x WHERE upper(regexp_replace(trim(x."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.name), '\s+', ' ', 'g')));

-- Categories
SELECT setval(pg_get_serial_sequence('"Categories"', 'Id'), GREATEST((SELECT COALESCE(max("Id"), 0) FROM "Categories"), 1));
INSERT INTO "Categories" ("Name", "UnitId", "IsSpecialityProduct", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT v.name, (SELECT min(u."Id") FROM "Units" u WHERE upper(regexp_replace(trim(u."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.unit), '\s+', ' ', 'g'))), v.special::boolean, v.active::boolean, v.created::timestamp, v.updated::timestamp, v.by_user
FROM (VALUES
('Fertilizer', 'MT', 'False', 'True', '2026-04-21 16:02:36', '2026-04-21 16:02:36', 'current-user'),
('Specialty Products -  G', 'MT', 'False', 'True', '2026-04-21 16:02:52', '2026-06-22 16:25:45', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Specialty Products - Liq.', 'Ltr', 'False', 'True', '2026-04-21 16:03:05', '2026-04-21 16:03:05', 'current-user')
) AS v(name, unit, special, active, created, updated, by_user)
WHERE NOT EXISTS (SELECT 1 FROM "Categories" x WHERE upper(regexp_replace(trim(x."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.name), '\s+', ' ', 'g')));

-- Products
SELECT setval(pg_get_serial_sequence('"Products"', 'Id'), GREATEST((SELECT COALESCE(max("Id"), 0) FROM "Products"), 1));
INSERT INTO "Products" ("Name", "CategoryId", "ProductGroupId", "RPU", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT v.name, (SELECT min(c."Id") FROM "Categories" c WHERE upper(regexp_replace(trim(c."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.category), '\s+', ' ', 'g'))), (SELECT min(g."Id") FROM "ProductGroups" g WHERE upper(regexp_replace(trim(g."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.product_group), '\s+', ' ', 'g'))), v.rpu::numeric, v.active::boolean, v.created::timestamp, v.updated::timestamp, v.by_user
FROM (VALUES
('Urea', 'Fertilizer', 'Fertilizer - Urea', '5570', 'True', '2026-04-29 12:57:27', '2026-06-22 11:28:46', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('DAP', 'Fertilizer', 'Fertilizer - Other Products', '24870', 'True', '2026-05-06 15:07:58', '2026-06-22 12:51:51', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('20-20-0-13', 'Fertilizer', 'Fertilizer - Other Products', '36243', 'True', '2026-05-06 15:08:04', '2026-06-22 12:52:12', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('10-26-26', 'Fertilizer', 'Fertilizer - Other Products', '41406', 'True', '2026-05-06 15:08:09', '2026-06-22 12:52:32', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('17-17-17', 'Fertilizer', 'Fertilizer - Other Products', '34991', 'True', '2026-05-06 15:08:15', '2026-06-22 12:52:49', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('SSP-Powdered', 'Fertilizer', 'Fertilizer - Other Products', '11095', 'True', '2026-05-06 15:08:26', '2026-06-22 12:53:18', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('SSP-Granules', 'Fertilizer', 'Fertilizer - Other Products', '12230', 'True', '2026-05-06 15:08:37', '2026-06-22 12:53:41', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('16-20-0-13', 'Fertilizer', 'Fertilizer - Other Products', '25767', 'True', '2026-05-06 15:08:42', '2026-06-22 12:54:05', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('MOP', 'Fertilizer', 'Fertilizer - Other Products', '34339', 'True', '2026-05-06 15:08:53', '2026-06-22 12:54:26', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('ACL - Agri. Grade', 'Fertilizer', 'Fertilizer - Other Products', '26924', 'True', '2026-05-06 15:19:55', '2026-06-22 12:54:44', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('ACL - Indl. Grade', 'Fertilizer', 'Fertilizer - Other Products', '35000', 'True', '2026-05-06 15:20:08', '2026-06-22 12:55:01', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Ammonium Sulphate', 'Fertilizer', 'Fertilizer - Other Products', '24024', 'True', '2026-05-06 15:20:26', '2026-06-22 12:55:18', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('14-35-14', 'Fertilizer', 'Fertilizer - Other Products', '45675', 'True', '2026-05-06 15:44:30', '2026-06-22 12:55:34', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('12-32-16', 'Fertilizer', 'Fertilizer - Other Products', '44875', 'True', '2026-05-06 15:44:37', '2026-06-22 12:55:53', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('28-28-00', 'Fertilizer', 'Fertilizer - Other Products', '48675', 'True', '2026-05-06 15:44:45', '2026-06-22 12:56:10', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('24-24-00', 'Fertilizer', 'Fertilizer - Other Products', '45675', 'True', '2026-05-06 15:44:53', '2026-06-22 12:56:28', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('19-19-19', 'Fertilizer', 'Fertilizer - Other Products', '44675', 'True', '2026-05-06 15:45:01', '2026-06-22 12:56:44', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('16-16-16', 'Fertilizer', 'Fertilizer - Other Products', '44575', 'True', '2026-05-06 15:45:08', '2026-06-22 12:57:04', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Gypsum Bulk', 'Fertilizer', 'Fertilizer - Other Products', '2534', 'True', '2026-05-15 17:17:36', '2026-06-22 12:57:37', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Gypsum Brand', 'Fertilizer', 'Fertilizer - Other Products', '2897', 'True', '2026-05-15 17:17:49', '2026-06-22 12:57:54', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Technical Grade Urea', 'Fertilizer', 'Fertilizer - Other Products', '44306', 'True', '2026-05-15 18:29:50', '2026-06-22 12:58:13', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('00:40:44', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '360150.00', 'True', '2026-06-22 12:04:13', '2026-06-22 12:04:13', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Scytoz-Liquid', 'Specialty Products - Liq.', 'PGR – Liquid', '696.00', 'True', '2026-06-22 19:02:33', '2026-06-22 19:02:33', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('DAP Spray (NPK-6.5:17:0)', 'Specialty Products - Liq.', 'Nano Fertilizers', '1155.00', 'True', '2026-06-22 19:03:03', '2026-06-22 19:03:03', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Maha Shakthi (N-16%)', 'Specialty Products - Liq.', 'Nano Fertilizers', '504.00', 'True', '2026-06-22 19:03:20', '2026-06-22 19:03:20', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('N-Phos (NPK-9:9:0)', 'Specialty Products - Liq.', 'Nano Fertilizers', '1050.00', 'True', '2026-06-22 19:03:38', '2026-06-22 19:03:38', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Shakthi', 'Specialty Products - Liq.', 'Nano Fertilizers', '410.00', 'True', '2026-06-22 19:03:58', '2026-06-22 19:03:58', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('BO 10%', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '504.00', 'True', '2026-06-22 19:04:31', '2026-06-22 19:04:31', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('CA 11', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '357.00', 'True', '2026-06-22 19:04:48', '2026-06-22 19:04:48', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('GR 9', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '441.00', 'True', '2026-06-22 19:05:03', '2026-06-22 19:05:03', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('GR 10', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '441.00', 'True', '2026-06-22 19:05:26', '2026-06-22 19:05:26', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Flourish-Liquid', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '490.00', 'True', '2026-06-22 19:05:41', '2026-06-22 19:05:41', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('ZENOX', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '800.00', 'True', '2026-06-22 19:05:58', '2026-06-22 19:05:58', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('eMPower-Liquid', 'Specialty Products - Liq.', 'Bio Stimulant - Liquid', '468.30', 'True', '2026-06-22 19:06:21', '2026-06-22 19:06:21', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('KROMn - Liquid', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '525.00', 'True', '2026-06-22 19:06:52', '2026-06-22 19:06:52', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Max - Liquid', 'Specialty Products - Liq.', 'Micro Nutrient - Liquid', '433.00', 'True', '2026-06-22 19:07:10', '2026-06-22 19:07:10', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('BOGL', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1000.00', 'True', '2026-06-22 19:07:39', '2026-06-22 19:07:39', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('CAGL', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1000.00', 'True', '2026-06-22 19:07:58', '2026-06-22 19:07:58', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('CAMAG', 'Specialty Products - Liq.', 'Liquid Fertilizer', '473.00', 'True', '2026-06-22 19:08:24', '2026-06-22 19:08:24', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Tri-Magik (NPK-11:11:8) (Chilli)', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1312.50', 'True', '2026-06-22 19:08:41', '2026-06-22 19:08:41', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Tri-Magik (NPK-11:11:8) (Melon)', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1312.50', 'True', '2026-06-22 19:09:01', '2026-06-22 19:09:01', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Tri-Magik (NPK-11:11:8) (Tobacco)', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1312.50', 'True', '2026-06-22 19:09:20', '2026-06-22 19:09:20', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Tri-Magik (NPK-11:11:8) (Tomato)', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1312.50', 'True', '2026-06-22 19:09:34', '2026-06-22 19:09:34', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Tri-Magik (NPK-11:11:8) (Sugarcane)', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1312.50', 'True', '2026-06-22 19:09:49', '2026-06-22 19:09:49', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('ZNGL', 'Specialty Products - Liq.', 'Liquid Fertilizer', '1000.00', 'True', '2026-06-22 19:10:06', '2026-06-22 19:10:06', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Neem Gold - 300 ppm', 'Specialty Products - Liq.', 'Organic Pesticides', '371.00', 'True', '2026-06-22 19:11:25', '2026-06-22 19:11:44', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Neem Gold - 1500 ppm', 'Specialty Products - Liq.', 'Organic Pesticides', '528.00', 'True', '2026-06-22 19:12:01', '2026-06-22 19:12:01', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Neem Gold - 3000 ppm', 'Specialty Products - Liq.', 'Organic Pesticides', '761.00', 'True', '2026-06-22 19:12:15', '2026-06-22 19:12:15', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Neem Gold - 10000 ppm', 'Specialty Products - Liq.', 'Organic Pesticides', '2730.00', 'True', '2026-06-22 19:12:30', '2026-06-22 19:12:30', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bhoomi-P - liq', 'Specialty Products - Liq.', 'Bio Fertilizers - Liquid', '500.00', 'True', '2026-06-22 19:13:24', '2026-06-22 19:13:24', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Tejas-K - liq', 'Specialty Products - Liq.', 'Bio Fertilizers - Liquid', '500.00', 'True', '2026-06-22 19:13:43', '2026-06-22 19:13:43', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Vajra-NPK Consortium -liq', 'Specialty Products - Liq.', 'Bio Fertilizers - Liquid', '500.00', 'True', '2026-06-22 19:14:05', '2026-06-22 19:14:05', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('OSA', 'Specialty Products - Liq.', 'Beneficial Element Fertilizer - Liquid', '504.00', 'True', '2026-06-22 19:14:26', '2026-06-22 19:14:26', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('PRASARAK', 'Specialty Products - Liq.', 'Spreading Agent-Liquid', '667.00', 'True', '2026-06-22 19:14:43', '2026-06-22 19:14:43', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('00:43:56', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '630000.00', 'True', '2026-06-22 19:15:39', '2026-06-22 19:15:39', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('00:60:20', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '189000.00', 'True', '2026-06-22 19:15:59', '2026-06-22 19:15:59', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('13:05:26', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '102375.00', 'True', '2026-06-22 19:16:27', '2026-06-22 19:16:27', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('13:40:13', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '127628.00', 'True', '2026-06-22 19:16:42', '2026-06-22 19:16:42', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('14:48:00', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '191800.00', 'True', '2026-06-22 19:17:02', '2026-06-22 19:17:02', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('16:08:24', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '120750.00', 'True', '2026-06-22 19:17:23', '2026-06-22 19:17:23', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('19:19:19', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '117075.00', 'True', '2026-06-22 19:17:37', '2026-06-22 19:17:37', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('28:28:00', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '129300.00', 'True', '2026-06-22 19:17:51', '2026-06-22 19:17:51', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('30:10:10', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', '149100.00', 'True', '2026-06-22 19:18:09', '2026-06-22 19:18:09', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('CN', 'Specialty Products -  G', 'WS Complex Fertilizers', '86835.00', 'True', '2026-06-22 19:18:32', '2026-06-22 19:18:32', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('KNO3', 'Specialty Products -  G', 'WS Complex Fertilizers', '139125.00', 'True', '2026-06-22 19:18:47', '2026-06-22 19:18:47', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('MAP', 'Specialty Products -  G', 'WS Complex Fertilizers', '154875.00', 'True', '2026-06-22 19:19:04', '2026-06-22 19:19:04', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('MKP', 'Specialty Products -  G', 'WS Complex Fertilizers', '183225.00', 'True', '2026-06-22 19:19:18', '2026-06-22 19:19:18', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('N-21', 'Specialty Products -  G', 'Straight Fertilizers', '76545.00', 'True', '2026-06-22 19:19:54', '2026-06-22 19:19:54', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Posh', 'Specialty Products -  G', 'Straight Fertilizers', '81900.00', 'True', '2026-06-22 19:20:08', '2026-06-22 19:20:08', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Potasse Granule', 'Specialty Products -  G', 'Straight Fertilizers', '10500.00', 'True', '2026-06-22 19:20:25', '2026-06-22 19:20:25', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Potasse Powder', 'Specialty Products -  G', 'Straight Fertilizers', '9975.00', 'True', '2026-06-22 19:20:40', '2026-06-22 19:20:40', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Rock Phosphate - 18%', 'Specialty Products -  G', 'Straight Fertilizers', '9765.00', 'True', '2026-06-22 19:20:55', '2026-06-22 19:20:55', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Rock Phosphate - 22%', 'Specialty Products -  G', 'Straight Fertilizers', '11405.00', 'True', '2026-06-22 19:21:11', '2026-06-22 19:21:11', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Rock Phosphate - 27-28%', 'Specialty Products -  G', 'Straight Fertilizers', '18041.00', 'True', '2026-06-22 19:21:26', '2026-06-22 19:21:26', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('SOP', 'Specialty Products -  G', 'Straight Fertilizers', '110775.00', 'True', '2026-06-22 19:21:49', '2026-06-22 19:21:49', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('SOP SG', 'Specialty Products -  G', 'Straight Fertilizers', '71374.85', 'True', '2026-06-22 19:22:03', '2026-06-22 19:22:03', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('SSP - Granules', 'Specialty Products -  G', 'Straight Fertilizers', '10600.00', 'True', '2026-06-22 19:22:20', '2026-06-22 19:22:20', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('SSP - Powder', 'Specialty Products -  G', 'Straight Fertilizers', '9800.00', 'True', '2026-06-22 19:22:36', '2026-06-22 19:22:36', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('12:11:18', 'Specialty Products -  G', 'Complex Fertilizer', '94762.00', 'True', '2026-06-22 19:23:15', '2026-06-22 19:23:15', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Boro CN', 'Specialty Products -  G', 'Fortified Fertilizers', '86275.00', 'True', '2026-06-22 19:23:34', '2026-06-22 19:23:34', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Fortified SSP (Zinc&Boron) - G', 'Specialty Products -  G', 'Fortified Fertilizers', '11548.00', 'True', '2026-06-22 19:23:51', '2026-06-22 19:23:51', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Zincated SSP - G', 'Specialty Products -  G', 'Fortified Fertilizers', '9997.00', 'True', '2026-06-22 19:24:05', '2026-06-22 19:24:05', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Zincated SSP - P', 'Specialty Products -  G', 'Fortified Fertilizers', '9508.00', 'True', '2026-06-22 19:24:19', '2026-06-22 19:24:19', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bentonite Sulphur', 'Specialty Products -  G', 'Sec. Nutrient Fertilizer', '58635.29', 'True', '2026-06-22 19:24:40', '2026-06-22 19:24:40', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Keerthi', 'Specialty Products -  G', 'Sec. Nutrient Fertilizer', '11080.00', 'True', '2026-06-22 19:24:55', '2026-06-22 19:24:55', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Sulphur 90% WDG', 'Specialty Products -  G', 'Sec. Nutrient Fertilizer', '115500.00', 'True', '2026-06-22 19:25:12', '2026-06-22 19:25:12', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Areka', 'Specialty Products -  G', 'Organic Fertilizers', '14805.00', 'True', '2026-06-22 19:26:08', '2026-06-22 19:26:08', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bone Powder', 'Specialty Products -  G', 'Organic Fertilizers', '31500.00', 'True', '2026-06-22 19:26:24', '2026-06-22 19:26:24', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Deepam', 'Specialty Products -  G', 'Organic Fertilizers', '9713.00', 'True', '2026-06-22 19:26:39', '2026-06-22 19:26:39', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Granoz', 'Specialty Products -  G', 'Organic Fertilizers', '86782.50', 'True', '2026-06-22 19:26:53', '2026-06-22 19:26:53', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Jyothi', 'Specialty Products -  G', 'Organic Fertilizers', '7403.00', 'True', '2026-06-22 19:27:07', '2026-06-22 19:27:07', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Organic Potash (Powder)', 'Specialty Products -  G', 'Organic Fertilizers', '10290.00', 'True', '2026-06-22 19:27:21', '2026-06-22 19:27:21', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('PROM-Granules', 'Specialty Products -  G', 'Organic Fertilizers', '12338.00', 'True', '2026-06-22 19:27:36', '2026-06-22 19:27:36', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('PROM-Powder', 'Specialty Products -  G', 'Organic Fertilizers', '10238.00', 'True', '2026-06-22 19:27:50', '2026-06-22 19:27:50', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Shera Meal', 'Specialty Products -  G', 'Organic Fertilizers', '28875.00', 'True', '2026-06-22 19:28:06', '2026-06-22 19:28:06', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Castor Cake', 'Specialty Products -  G', 'Non-edible de-oiled Cake Fertilizer', '21525.00', 'True', '2026-06-22 19:28:25', '2026-06-22 19:28:25', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Jayanthi', 'Specialty Products -  G', 'Non-edible de-oiled Cake Fertilizer', '24465.00', 'True', '2026-06-22 19:28:42', '2026-06-22 19:28:42', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Neem Cake', 'Specialty Products -  G', 'Non-edible de-oiled Cake Fertilizer', '28875.00', 'True', '2026-06-22 19:28:57', '2026-06-22 19:28:57', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Sangamam', 'Specialty Products -  G', 'Non-edible de-oiled Cake Fertilizer', '22686.09', 'True', '2026-06-22 19:29:15', '2026-06-22 19:29:15', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Boro Gain', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '262800.83', 'True', '2026-06-22 19:30:14', '2026-06-22 19:30:14', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Boro King', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '400964.00', 'True', '2026-06-22 19:30:29', '2026-06-22 19:30:29', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Boro X', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '160427.00', 'True', '2026-06-22 19:30:52', '2026-06-22 19:30:52', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Copper Sulphate', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '448875.00', 'True', '2026-06-22 19:31:07', '2026-06-22 19:31:07', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Ferrous EDTA', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '472500.00', 'True', '2026-06-22 19:31:38', '2026-06-22 19:31:38', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Flourish', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '377066.00', 'True', '2026-06-22 19:31:54', '2026-06-22 19:31:54', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Magnesium Sulphate', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '23730.00', 'True', '2026-06-22 19:32:12', '2026-06-22 19:32:12', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Nourish', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '73710.00', 'True', '2026-06-22 19:32:26', '2026-06-22 19:32:26', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Nourish -Drip', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '141750.00', 'True', '2026-06-22 19:32:41', '2026-06-22 19:32:41', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Zinc EDTA', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '663679.00', 'True', '2026-06-22 19:32:54', '2026-06-22 19:32:54', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Zinc Sulphate 21%', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '76059.00', 'True', '2026-06-22 19:33:07', '2026-06-22 19:33:07', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Zinc Sulphate 33% Granules', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '159300.00', 'True', '2026-06-22 19:33:21', '2026-06-22 19:33:21', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Zinc Sulphate 33% Powder', 'Specialty Products -  G', 'Micro Nutrient Fertilizers', '118985.00', 'True', '2026-06-22 19:33:37', '2026-06-22 19:33:37', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('eMPower-Granules', 'Specialty Products -  G', 'Bio Stimulant - Granules', '70375.00', 'True', '2026-06-22 19:34:18', '2026-06-22 19:34:18', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Green Charge', 'Specialty Products -  G', 'Bio Stimulant - Granules', '50400.00', 'True', '2026-06-22 19:34:37', '2026-06-22 19:34:37', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Max-Granules', 'Specialty Products -  G', 'Bio Stimulant - Granules', '45150.00', 'True', '2026-06-22 19:34:53', '2026-06-22 19:34:53', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Bhoomi-P', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '100000.00', 'True', '2026-06-22 19:35:18', '2026-06-22 19:35:18', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Nitfix (Rhizobium)', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '7350000.00', 'True', '2026-06-22 19:35:40', '2026-06-22 19:35:40', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Tejas-K', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '179650.00', 'True', '2026-06-22 19:35:56', '2026-06-22 19:35:56', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Vajra-NPK Consortium', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '350000.00', 'True', '2026-06-22 19:36:12', '2026-06-22 19:36:12', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Vonder (VAM)', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '2436000.00', 'True', '2026-06-22 19:36:26', '2026-06-22 19:36:26', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Vonder Max', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '131250.00', 'True', '2026-06-22 19:36:39', '2026-06-22 19:36:39', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Vonder Plus', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '1260000.00', 'True', '2026-06-22 19:36:54', '2026-06-22 19:36:54', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('SILICON - G', 'Specialty Products -  G', 'Beneficial Element Fertilizer', '9450.00', 'True', '2026-06-22 19:37:24', '2026-06-22 19:37:24', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('Konsorzio - Liquid', 'Specialty Products - Liq.', 'Bio Fertilizers - Liquid', '525.00', 'True', '2026-06-22 20:44:46', '2026-06-22 20:44:46', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('MOB - K (Potassium Granule)', 'Specialty Products -  G', 'Bio Fertilizers - Solids', '130000.00', 'True', '2026-06-22 20:47:45', '2026-06-22 20:47:45', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('00:09:46', 'Specialty Products -  G', 'NPK WS Mixture of Fertilizers', NULL, 'True', '2026-06-23 19:18:08', '2026-06-23 19:18:08', '56dddef2-bb00-44be-a9b4-0dbc493f4687'),
('16 20 0', 'Fertilizer', 'Fertilizer - Other Products', '34552', 'True', '2026-07-10 15:36:33', '2026-07-10 15:36:33', 'd1a37744-b9ca-4c5a-8ae1-7b4efdd22d9b'),
('10:26:26', 'Fertilizer', 'Fertilizer - Other Products', '1500', 'True', '2026-07-21 13:47:56', '2026-07-21 13:47:56', '7cf4962c-753e-4aa1-891b-88f9db9b1bb8'),
('20:20:0:13', 'Fertilizer', 'Fertilizer - Other Products', '26000', 'True', '2026-07-27 11:43:00', '2026-07-27 11:43:00', 'a6656496-7228-463f-b38d-3e37dd2133ba'),
('KEERTHI', 'Fertilizer', 'Straight Fertilizers', '900', 'True', '2026-07-27 11:56:41', '2026-07-27 11:56:41', 'a6656496-7228-463f-b38d-3e37dd2133ba'),
('NC UREA', 'Fertilizer', 'Fertilizer - Urea', '266', 'True', '2026-07-31 14:44:28', '2026-07-31 14:44:28', '10d4bd5e-a28a-4467-994b-b8c0dca76d5c'),
('SULPHAMAX', 'Specialty Products -  G', 'Sec. Nutrient Fertilizer', '100', 'True', '2026-08-24 17:56:03', '2026-08-24 17:56:03', '9e88f73c-2767-48ff-b873-f518392280fd'),
('SPIC SILICON', 'Specialty Products -  G', 'Beneficial Element Fertilizer', '9455', 'True', '2026-09-12 19:11:16', '2026-09-12 19:11:16', '4e83f982-0e3f-4d03-8103-b42180cfc940'),
('COMBI', 'Fertilizer', 'Micro Nutrient Fertilizers', '450', 'True', '2026-09-17 12:50:56', '2026-09-17 12:50:56', 'b081e72e-15af-4a27-8c3a-fbfe51887dc9'),
('MKP', 'Fertilizer', 'NPK WS Mixture of Fertilizers', '4800', 'True', '2026-09-17 12:55:00', '2026-09-17 12:55:00', 'b081e72e-15af-4a27-8c3a-fbfe51887dc9'),
('2', 'Fertilizer', 'NPK WS Mixture of Fertilizers', NULL, 'True', '2026-10-07 10:13:46', '2026-10-07 10:13:46', 'ec4ed9c3-a6b8-48f8-8821-1e49f64f647f'),
('NEEM COATED UREA', 'Fertilizer', 'Fertilizer - Urea', '5557', 'True', '2026-10-13 08:08:50', '2026-10-13 08:08:50', '8bc41fed-58d3-49c8-9c09-d21db563a589'),
('16:20:0:13', 'Fertilizer', 'Straight Fertilizers', '27000', 'True', '2026-10-21 04:12:44', '2026-10-21 04:12:44', '688fdfb0-ce08-4ef7-a0f5-9e9decac8c10'),
('15.15.15', 'Fertilizer', 'NPK WS Mixture of Fertilizers', '27000', 'True', '2026-10-25 17:00:09', '2026-10-25 17:00:09', 'a4f596bb-a065-4ed7-8f3a-870a355130b0'),
('abda gold', 'Specialty Products -  G', 'Bio Stimulant - Granules', '100000', 'True', '2026-10-25 17:17:13', '2026-10-25 17:17:13', 'a4f596bb-a065-4ed7-8f3a-870a355130b0'),
('sagarika', 'Specialty Products -  G', 'Bio Stimulant - Granules', '45000', 'True', '2026-10-25 17:17:43', '2026-10-25 17:17:43', 'a4f596bb-a065-4ed7-8f3a-870a355130b0'),
('20:20:00;13', 'Fertilizer', 'Fertilizer - Other Products', NULL, 'True', '2026-12-03 11:35:08', '2026-12-03 11:35:08', '2946d5f7-47fe-4fb2-be82-39fdb06b0f9a'),
('NPK', 'Fertilizer', 'NPK WS Mixture of Fertilizers', '2000', 'True', '2026-12-15 11:02:47', '2026-12-15 11:02:47', 'b081e72e-15af-4a27-8c3a-fbfe51887dc9'),
('20:20:00:13', 'Fertilizer', 'Complex Fertilizer', '1800', 'True', '2026-12-17 07:58:53', '2026-12-17 07:58:53', '9a1978ce-a24d-4e62-8065-91397f6e45bc'),
('19:19:19', 'Fertilizer', 'NPK WS Mixture of Fertilizers', '150000', 'True', '2026-12-20 16:02:54', '2026-12-20 16:02:54', '4fbc75d8-4c08-42a8-93bb-bb854859cc1b'),
('eMpower Gr', 'Specialty Products -  G', 'Bio Stimulant - Granules', NULL, 'True', '2026-12-20 16:03:54', '2026-12-20 16:03:54', '4fbc75d8-4c08-42a8-93bb-bb854859cc1b'),
('APS', 'Fertilizer', 'NPK WS Mixture of Fertilizers', '1800', 'True', '2026-12-25 07:01:56', '2026-12-25 07:01:56', 'a8dde222-285f-45cb-99f3-7fa243ab7e4f')
) AS v(name, category, product_group, rpu, active, created, updated, by_user)
WHERE NOT EXISTS (SELECT 1 FROM "Products" x WHERE upper(regexp_replace(trim(x."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.name), '\s+', ' ', 'g')) AND x."CategoryId" IN (SELECT c."Id" FROM "Categories" c WHERE upper(regexp_replace(trim(c."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.category), '\s+', ' ', 'g'))));

-- IfmsProducts
SELECT setval(pg_get_serial_sequence('"IfmsProducts"', 'Id'), GREATEST((SELECT COALESCE(max("Id"), 0) FROM "IfmsProducts"), 1));
INSERT INTO "IfmsProducts" ("Name", "CategoryId", "IsActive", "CreatedAt", "UpdatedAt", "UpdatedBy")
SELECT v.name, (SELECT min(c."Id") FROM "Categories" c WHERE upper(regexp_replace(trim(c."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.category), '\s+', ' ', 'g'))), v.active::boolean, v.created::timestamp, v.updated::timestamp, v.by_user
FROM (VALUES
('SSP-Granular', 'Fertilizer', 'True', '2026-08-06 09:16:35', '2026-08-06 09:16:35', '28d3bbe2-b332-4239-93e8-99380620b595'),
('Imported 20-20-0-13', 'Fertilizer', 'True', '2026-08-06 09:16:35', '2026-08-06 09:16:35', '28d3bbe2-b332-4239-93e8-99380620b595'),
('Imported 16-20-0-13', 'Fertilizer', 'True', '2026-08-06 09:16:35', '2026-08-06 09:16:35', '28d3bbe2-b332-4239-93e8-99380620b595'),
('Imported 10-26-26', 'Fertilizer', 'True', '2026-08-06 09:16:35', '2026-08-06 09:16:35', '28d3bbe2-b332-4239-93e8-99380620b595'),
('Imported DAP', 'Fertilizer', 'True', '2026-08-06 09:16:35', '2026-08-06 09:16:35', '28d3bbe2-b332-4239-93e8-99380620b595'),
('FOM-Packed', 'Fertilizer', 'True', '2026-08-06 09:18:10', '2026-08-06 09:18:10', '28d3bbe2-b332-4239-93e8-99380620b595'),
('Neem Coated Urea(45 Kg)', 'Fertilizer', 'True', '2026-08-20 09:59:01', '2026-08-20 09:59:01', '28d3bbe2-b332-4239-93e8-99380620b595'),
('Urea(50 Kg)', 'Fertilizer', 'True', '2026-08-21 05:56:17', '2026-08-21 05:56:17', '28d3bbe2-b332-4239-93e8-99380620b595'),
('15-15-15', 'Fertilizer', 'True', '2026-12-12 01:29:36', '2026-12-12 01:29:36', 'ifms-master-fix-20261212'),
('Imported Neem Coated Urea(45 Kg)', 'Fertilizer', 'True', '2026-12-12 01:29:36', '2026-12-12 01:29:36', 'ifms-master-fix-20261212'),
('Imported Urea(50 Kg)', 'Fertilizer', 'True', '2026-12-12 01:29:36', '2026-12-12 01:29:36', 'ifms-master-fix-20261212'),
('City Compost', 'Fertilizer', 'True', '2026-12-14 02:01:31', '2026-12-14 02:01:31', 'ifms-master-fix-20261214'),
('Imported 20-20-0', 'Fertilizer', 'True', '2026-12-14 02:01:31', '2026-12-14 02:01:31', 'ifms-master-fix-20261214'),
('Imported DAP Lite', 'Fertilizer', 'True', '2026-12-14 02:01:31', '2026-12-14 02:01:31', 'ifms-master-fix-20261214'),
('PROM-Packed', 'Fertilizer', 'True', '2026-12-14 02:01:31', '2026-12-14 02:01:31', 'ifms-master-fix-20261214')
) AS v(name, category, active, created, updated, by_user)
WHERE NOT EXISTS (SELECT 1 FROM "IfmsProducts" x WHERE upper(regexp_replace(trim(x."Name"), '\s+', ' ', 'g')) = upper(regexp_replace(trim(v.name), '\s+', ' ', 'g')));

COMMIT;
