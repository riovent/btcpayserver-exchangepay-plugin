-- Removes what the ExchangePay plugin left in the database of a BTCPay Server.
--
-- docs/removing.md says when to use this script, what it removes and what it leaves. In short:
--
--   * It is for a server from which the plugin is already uninstalled. While the plugin is installed,
--     its own page "Remove ExchangePay from this server" does the same through BTCPay Server itself.
--   * Stop BTCPay Server first, or restart it right after the script. A running server keeps stores
--     and settings in memory and writes the old values back with its next save.
--   * Make a backup first. What the script removes cannot be brought back.
--   * Run it on BTCPay Server's own database, as the database user BTCPay Server itself uses:
--         psql --set ON_ERROR_STOP=1 --file remove-exchangepay.sql
--     It is one transaction: all of it happens or none of it. It can be run a second time; the second
--     run finds nothing to do.

BEGIN;

-- Something that still holds one of the tables must not make the script wait for good.
SET LOCAL lock_timeout = '30s';

-- ---------------------------------------------------------------------------------------------------
-- What the steps below share. The functions live in the session's own schema, and the script drops
-- them again at its end.
-- ---------------------------------------------------------------------------------------------------

-- Every payment method and payout method of the plugin ends like this, as in USDT-EXCHANGEPAY.
CREATE FUNCTION pg_temp.is_exchangepay(method text) RETURNS boolean
    LANGUAGE sql IMMUTABLE
    AS $$ SELECT coalesce(method ILIKE '%-EXCHANGEPAY', false) $$;

-- The rate sources of the plugin, by the names a store's rate settings call them: one for every
-- exchange, and the one that combines them.
CREATE FUNCTION pg_temp.is_exchangepay_rate_source(source text) RETURNS boolean
    LANGUAGE sql IMMUTABLE
    AS $$ SELECT coalesce(lower(source) = ANY (ARRAY[
        'cex',
        'cexbinance',
        'cexbitget',
        'cexbitstamp',
        'cexbybit',
        'cexcoinbase',
        'cexcryptocom',
        'cexgate',
        'cexkraken',
        'cexkucoin',
        'cexokx',
        'cexwhitebit'
    ]), false) $$;

-- A store's settings without the plugin: the limits set for its payment methods, its methods among the
-- excluded ones, and a rate source of the plugin the store prefers. Without the plugin that source does
-- not exist, and a store that prefers a source that does not exist gets no rates at all; emptied, the
-- store takes the source BTCPay Server recommends. BTCPay Server writes an empty preference as null in
-- a store and leaves it out of the settings new stores start with.
CREATE FUNCTION pg_temp.store_settings_without_exchangepay(settings jsonb, for_new_stores boolean) RETURNS jsonb
    LANGUAGE plpgsql IMMUTABLE
    AS $$
DECLARE
    rates text;
BEGIN
    IF jsonb_typeof(settings) IS DISTINCT FROM 'object' THEN
        RETURN settings;
    END IF;
    IF jsonb_typeof(settings -> 'paymentMethodCriteria') = 'array' THEN
        settings := jsonb_set(settings, '{paymentMethodCriteria}', (
            SELECT coalesce(jsonb_agg(item ORDER BY place), '[]'::jsonb)
            FROM jsonb_array_elements(settings -> 'paymentMethodCriteria') WITH ORDINALITY AS criteria (item, place)
            WHERE NOT pg_temp.is_exchangepay(item ->> 'paymentMethod')));
    END IF;
    IF jsonb_typeof(settings -> 'excludedPaymentMethods') = 'array' THEN
        settings := jsonb_set(settings, '{excludedPaymentMethods}', (
            SELECT coalesce(jsonb_agg(item ORDER BY place), '[]'::jsonb)
            FROM jsonb_array_elements(settings -> 'excludedPaymentMethods') WITH ORDINALITY AS excluded (item, place)
            WHERE NOT pg_temp.is_exchangepay(item #>> '{}')));
    END IF;
    FOREACH rates IN ARRAY ARRAY['primaryRateSettings', 'fallbackRateSettings'] LOOP
        IF pg_temp.is_exchangepay_rate_source(settings #>> ARRAY[rates, 'preferredExchange']) THEN
            settings := CASE
                WHEN for_new_stores THEN settings #- ARRAY[rates, 'preferredExchange']
                ELSE jsonb_set(settings, ARRAY[rates, 'preferredExchange'], 'null'::jsonb)
            END;
        END IF;
    END LOOP;
    RETURN settings;
END
$$;

-- The settings new stores start with, without the plugin: the default payment method when it is one of
-- the plugin's, and the same settings as in a store.
CREATE FUNCTION pg_temp.store_template_without_exchangepay(template jsonb) RETURNS jsonb
    LANGUAGE plpgsql IMMUTABLE
    AS $$
BEGIN
    IF pg_temp.is_exchangepay(template ->> 'defaultPaymentMethodId') THEN
        template := template - 'defaultPaymentMethodId';
    END IF;
    IF jsonb_typeof(template -> 'blob') = 'object' THEN
        template := jsonb_set(template, '{blob}', pg_temp.store_settings_without_exchangepay(template -> 'blob', true));
    END IF;
    RETURN template;
END
$$;

-- An invoice without the plugin, as far as the invoice can do without it.
--
-- A prompt of the plugin that never received a payment is removed. A prompt that did stays, because
-- BTCPay Server works the invoice's totals out from its prompts and its payments together; it loses what
-- only the store's owner may read, which BTCPay Server hands out as stored once the plugin is gone.
-- Where such a prompt stands beside prompts of other methods it becomes the invoice's default method:
-- BTCPay Server's checkout page then finds no handler for the default and shows the receipt, where
-- otherwise it would fail on the prompt without handler.
CREATE FUNCTION pg_temp.invoice_without_exchangepay(invoice jsonb, paid_methods text[]) RETURNS jsonb
    LANGUAGE plpgsql IMMUTABLE
    AS $$
DECLARE
    prompts jsonb := invoice -> 'prompts';
    method text;
    kept text[] := '{}';
    by_default text;
BEGIN
    IF jsonb_typeof(invoice) IS DISTINCT FROM 'object' OR jsonb_typeof(prompts) IS DISTINCT FROM 'object' THEN
        RETURN invoice;
    END IF;
    IF NOT EXISTS (SELECT FROM jsonb_object_keys(prompts) AS key WHERE pg_temp.is_exchangepay(key)) THEN
        RETURN invoice;
    END IF;
    FOR method IN
        SELECT key FROM jsonb_object_keys(prompts) AS key WHERE pg_temp.is_exchangepay(key) ORDER BY key COLLATE "C"
    LOOP
        IF upper(method) = ANY (paid_methods) THEN
            kept := kept || method;
            IF jsonb_typeof(prompts -> method -> 'details') = 'object' THEN
                prompts := jsonb_set(prompts, ARRAY[method, 'details'],
                    (prompts -> method -> 'details') - ARRAY['exchange', 'accountId', 'accountLabel', 'reservationId', 'giftCards']);
            END IF;
        ELSE
            prompts := prompts - method;
        END IF;
    END LOOP;
    invoice := jsonb_set(invoice, '{prompts}', prompts);

    by_default := CASE WHEN jsonb_typeof(invoice -> 'defaultPaymentMethod') = 'string' THEN invoice ->> 'defaultPaymentMethod' END;
    IF cardinality(kept) > 0 AND (SELECT count(*) FROM jsonb_object_keys(prompts)) > cardinality(kept) THEN
        IF by_default IS NULL OR NOT by_default = ANY (kept) THEN
            invoice := jsonb_set(invoice, '{defaultPaymentMethod}', to_jsonb(kept[1]));
        END IF;
    ELSIF pg_temp.is_exchangepay(by_default) AND NOT prompts ? by_default THEN
        invoice := invoice - 'defaultPaymentMethod';
    END IF;
    RETURN invoice;
END
$$;

-- ---------------------------------------------------------------------------------------------------
-- 1. The stores stop naming the plugin. A store that does not name it is not written.
-- ---------------------------------------------------------------------------------------------------

WITH cleaned AS (
    SELECT
        "Id",
        CASE
            WHEN jsonb_typeof("DerivationStrategies") = 'object' THEN "DerivationStrategies" - ARRAY(
                SELECT method FROM jsonb_object_keys("DerivationStrategies") AS method WHERE pg_temp.is_exchangepay(method))
            ELSE "DerivationStrategies"
        END AS methods,
        CASE WHEN pg_temp.is_exchangepay("DefaultCrypto") THEN NULL ELSE "DefaultCrypto" END AS default_method,
        pg_temp.store_settings_without_exchangepay("StoreBlob", false) AS settings
    FROM "Stores"
)
UPDATE "Stores" AS store
SET "DerivationStrategies" = cleaned.methods, "DefaultCrypto" = cleaned.default_method, "StoreBlob" = cleaned.settings
FROM cleaned
WHERE cleaned."Id" = store."Id"
    AND (cleaned.methods, cleaned.default_method, cleaned.settings)
        IS DISTINCT FROM (store."DerivationStrategies", store."DefaultCrypto", store."StoreBlob");

-- The settings new stores start with, when the server keeps such a template and it names the plugin.
UPDATE "Settings"
SET "Value" = jsonb_set("Value", '{DefaultStoreTemplate}', pg_temp.store_template_without_exchangepay("Value" -> 'DefaultStoreTemplate'))
WHERE "Id" = 'BTCPayServer.Services.PoliciesSettings'
    AND jsonb_typeof("Value" -> 'DefaultStoreTemplate') = 'object'
    AND pg_temp.store_template_without_exchangepay("Value" -> 'DefaultStoreTemplate') IS DISTINCT FROM ("Value" -> 'DefaultStoreTemplate');

-- ---------------------------------------------------------------------------------------------------
-- 2. Payouts through the plugin that still wait are cancelled: nothing is left that could pay them.
--    A payout in progress stays as it is. Whether its money left the exchange is to be looked up at the
--    exchange; the store's payouts page in BTCPay Server has tabs only for the payout methods that are
--    installed.
-- ---------------------------------------------------------------------------------------------------

UPDATE "Payouts"
SET "State" = 'Cancelled'
WHERE pg_temp.is_exchangepay("PayoutMethodId") AND "State" IN ('AwaitingApproval', 'AwaitingPayment');

-- ---------------------------------------------------------------------------------------------------
-- 3. The invoices lose the plugin's part. An invoice without a prompt of the plugin is not written.
-- ---------------------------------------------------------------------------------------------------

WITH cleaned AS (
    SELECT invoice."Id", pg_temp.invoice_without_exchangepay(invoice."Blob2", ARRAY(
        SELECT DISTINCT upper(payment."PaymentMethodId") FROM "Payments" AS payment WHERE payment."InvoiceDataId" = invoice."Id")) AS blob
    FROM "Invoices" AS invoice
    WHERE jsonb_path_exists(invoice."Blob2", '$.prompts.keyvalue() ? (@.key like_regex "-EXCHANGEPAY$" flag "i")')
)
UPDATE "Invoices" AS invoice
SET "Blob2" = cleaned.blob
FROM cleaned
WHERE cleaned."Id" = invoice."Id" AND cleaned.blob IS DISTINCT FROM invoice."Blob2";

-- ---------------------------------------------------------------------------------------------------
-- 4. The plugin's own tables, with everything in them, and the list of its migrations.
-- ---------------------------------------------------------------------------------------------------

DROP SCHEMA IF EXISTS "BTCPayServer.Plugins.ExchangePay" CASCADE;
DROP TABLE IF EXISTS "__EFMigrationsHistory_ExchangePay";

-- The script's own functions go too: a session that goes on after it keeps nothing of it.
DROP FUNCTION pg_temp.invoice_without_exchangepay(jsonb, text[]);
DROP FUNCTION pg_temp.store_template_without_exchangepay(jsonb);
DROP FUNCTION pg_temp.store_settings_without_exchangepay(jsonb, boolean);
DROP FUNCTION pg_temp.is_exchangepay_rate_source(text);
DROP FUNCTION pg_temp.is_exchangepay(text);

COMMIT;
