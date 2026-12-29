-- Step 2: run in localspic after importing, so new rows get Ids above the imported ones.
DO $$
DECLARE
    t text;
    seq text;
BEGIN
    IF current_database() <> 'localspic' THEN
        RAISE EXCEPTION 'Stopped: this is "%", not localspic.', current_database();
    END IF;

    FOR t IN
        SELECT table_name FROM information_schema.columns
        WHERE table_schema = 'public' AND column_name = 'Id' AND data_type IN ('integer', 'bigint')
    LOOP
        seq := pg_get_serial_sequence(format('%I', t), 'Id');
        IF seq IS NOT NULL THEN
            EXECUTE format('SELECT setval(%L, COALESCE(max("Id"), 0) + 1, false) FROM %I', seq, t);
        END IF;
    END LOOP;
END $$;
