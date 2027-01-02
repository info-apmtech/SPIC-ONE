-- 2_update.sql : run only after checking the preview. Select all and run once.
BEGIN;
DROP TABLE IF EXISTS sdwa_map, sdwa_target;
CREATE TEMP TABLE sdwa_map ("ProductName" text, "SdwaGroup" text);
INSERT INTO sdwa_map VALUES
    ('00:40:44', 'Specialty Product'),
    ('00:60:20', 'Specialty Product'),
    ('13:05:26', 'Specialty Product'),
    ('13:40:13', 'Specialty Product'),
    ('14:48:00', 'Specialty Product'),
    ('19:19:19', 'Specialty Product'),
    ('20-20-0-13', 'NPK'),
    ('30:10:10', 'Specialty Product'),
    ('ACL - Agri. Grade', 'Specialty Product'),
    ('ACL - Indl. Grade', 'Others'),
    ('Areka', 'Specialty Product'),
    ('Bentonite Sulphur', 'Specialty Product'),
    ('Bone Powder', 'Specialty Product'),
    ('Boro CN', 'Specialty Product'),
    ('Boro Gain', 'Specialty Product'),
    ('Boro King', 'Specialty Product'),
    ('Boro X', 'Specialty Product'),
    ('Castor Cake', 'Specialty Product'),
    ('CN', 'Specialty Product'),
    ('Copper Sulphate', 'Specialty Product'),
    ('DAP', 'DAP'),
    ('Deepam', 'Specialty Product'),
    ('eMPower-Granules', 'Specialty Product'),
    ('eMPower-Liquid', 'Specialty Product'),
    ('Ferrous EDTA', 'Specialty Product'),
    ('Flourish', 'Specialty Product'),
    ('Flourish-Liquid', 'Specialty Product'),
    ('Fortified SSP (Zinc&Boron) - G', 'SSP'),
    ('Granoz', 'Specialty Product'),
    ('Gypsum Brand', 'Others'),
    ('Gypsum Bulk', 'Others'),
    ('Jayanthi', 'Specialty Product'),
    ('Jyothi', 'Specialty Product'),
    ('Keerthi', 'Specialty Product'),
    ('KNO3', 'Specialty Product'),
    ('Konsorzio - Liquid', 'Specialty Product'),
    ('KROMn - Liquid', 'Specialty Product'),
    ('Magnesium Sulphate', 'Specialty Product'),
    ('MAP', 'Specialty Product'),
    ('Max-Granules', 'Specialty Product'),
    ('MKP', 'Specialty Product'),
    ('MOB - K (Potassium Granule)', 'Specialty Product'),
    ('N-21', 'Specialty Product'),
    ('Neem Cake', 'Specialty Product'),
    ('Neem Gold - 10000 ppm', 'Specialty Product'),
    ('Neem Gold - 1500 ppm', 'Specialty Product'),
    ('Neem Gold - 300 ppm', 'Specialty Product'),
    ('Neem Gold - 3000 ppm', 'Specialty Product'),
    ('Nourish -Drip', 'Specialty Product'),
    ('Nourish', 'Specialty Product'),
    ('Organic Potash (Powder)', 'Specialty Product'),
    ('Posh', 'Specialty Product'),
    ('Potasse Granule', 'Specialty Product'),
    ('Potasse Powder', 'Specialty Product'),
    ('PROM-Granules', 'Specialty Product'),
    ('Rock Phosphate - 18%', 'Specialty Product'),
    ('Sangamam', 'Specialty Product'),
    ('Scytoz-Liquid', 'Specialty Product'),
    ('SILICON - G', 'Specialty Product'),
    ('SOP SG', 'Specialty Product'),
    ('SOP', 'Specialty Product'),
    ('SSP-Granules', 'SSP'),
    ('SSP - Powder', 'SSP'),
    ('SSP-Powdered', 'SSP'),
    ('Urea', 'Urea'),
    ('Vonder (VAM)', 'Specialty Product'),
    ('Zinc EDTA', 'Specialty Product'),
    ('Zinc Sulphate 21%', 'Specialty Product'),
    ('Zinc Sulphate 33% Granules', 'Specialty Product'),
    ('Zinc Sulphate 33% Powder', 'Specialty Product'),
    ('Zincated SSP - G', 'Specialty Product'),
    ('Zincated SSP - P', 'Specialty Product'),
    ('10-26-26', 'NPK'),
    ('12:11:18', 'Specialty Product'),
    ('16:08:24', 'Specialty Product'),
    ('Max - Liquid', 'Specialty Product'),
    ('Nitfix (Rhizobium)', 'Specialty Product'),
    ('Rock Phosphate - 22%', 'Specialty Product'),
    ('Rock Phosphate - 27-28%', 'Specialty Product'),
    ('Shakthi', 'Specialty Product'),
    ('Sulphur 90% WDG', 'Specialty Product'),
    ('Technical Grade Urea', 'Others'),
    ('Vonder Max', 'Specialty Product'),
    ('Vonder Plus', 'Specialty Product'),
    ('00:09:46', 'Specialty Product'),
    ('16-20-0-13', 'NPK'),
    ('17-17-17', 'NPK'),
    ('28:28:00', 'Specialty Product'),
    ('BO 10%', 'Specialty Product'),
    ('CA 11', 'Specialty Product'),
    ('CAMAG', 'Specialty Product'),
    ('GR 10', 'Specialty Product'),
    ('GR 9', 'Specialty Product'),
    ('Green Charge', 'Specialty Product'),
    ('MOP', 'MOP'),
    ('OSA', 'Specialty Product'),
    ('PRASARAK', 'Specialty Product'),
    ('PROM-Powder', 'Specialty Product'),
    ('Shera Meal', 'Specialty Product'),
    ('ZENOX', 'Specialty Product');

CREATE TEMP TABLE sdwa_target AS
SELECT p."Id" AS "ProductId", p."Name", m."SdwaGroup"
FROM "Products" p
JOIN (SELECT DISTINCT upper(regexp_replace("ProductName", '[ _-]', '', 'g')) AS k, "SdwaGroup" FROM sdwa_map) m
  ON m.k = upper(regexp_replace(btrim(p."Name"), '[ _-]', '', 'g'));

-- Old values, kept so the change can be undone. Fails (and changes nothing) if it already exists.
CREATE TABLE "DealerCreditLimitSalesData_SdwaBackup" AS
SELECT s."Id", s."SdwaProductGroup"
FROM "DealerCreditLimitSalesData" s
JOIN sdwa_target t ON t."ProductId" = s."ProductId"
WHERE s."SdwaProductGroup" IS DISTINCT FROM t."SdwaGroup";

UPDATE "DealerCreditLimitSalesData" s
SET "SdwaProductGroup" = t."SdwaGroup"
FROM sdwa_target t
WHERE t."ProductId" = s."ProductId"
  AND s."SdwaProductGroup" IS DISTINCT FROM t."SdwaGroup";

COMMIT;

SELECT count(*) AS rows_changed FROM "DealerCreditLimitSalesData_SdwaBackup";

-- To undo:
-- UPDATE "DealerCreditLimitSalesData" s SET "SdwaProductGroup" = b."SdwaProductGroup"
-- FROM "DealerCreditLimitSalesData_SdwaBackup" b WHERE b."Id" = s."Id";