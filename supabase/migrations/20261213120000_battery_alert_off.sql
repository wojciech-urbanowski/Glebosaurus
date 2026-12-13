-- Glebosaurus: alert „słaba bateria” czujnika domyślnie wyłączony (docs/ARCHITEKTURA.md, zasady 10 i 13). Wskazanie baterii
-- to szacunek z napięcia, zaniżany pod obciążeniem radia – czujniki tygodniami działają przy kilkunastu procentach, a czujnik,
-- który naprawdę padnie, i tak da alert „brak odczytów”. Alert baterii włącza się osobno przy czujniku
-- (sensors.low_battery_alert, w JSON lowBatteryAlert). Próg low_battery_percent zostaje: przy wyłączonym alercie tylko
-- podświetla baterię (pulpit, strona czujnika, raport), przy włączonym – jak dotąd – otwiera też alert.
--
-- Nowa kolumna z wartością false wyłącza alert we wszystkich istniejących czujnikach (także dodanych parowaniem zdalnym –
-- pair_complete wstawia czujnik z wartościami domyślnymi kolumn), a otwarte alerty „słaba bateria” ta migracja zamyka.
-- alert_open nie otwiera alertu baterii czujnika z wyłączonym alertem (created = false, alert = null): starszy nadawca,
-- który nie zna pola lowBatteryAlert, nie otworzy go ponownie i nie wyśle maila – zmiana działa od chwili migracji, bez
-- czekania na aktualizację agentów. Protokół zmienia się tylko przez dodanie pola (zasada 10); starsi agenci pole pomijają.
-- Funkcje zastąpione w całości opisują zmianę w komentarzu nad sobą.

alter table glebosaurus.sensors add column low_battery_alert boolean not null default false;

update glebosaurus.alerts set resolved_at = glebosaurus.clock() where kind = 'LowBattery' and resolved_at is null;

-- Jak w 20261121140000_owner_config.sql; zmiana: lowBatteryAlert (prawda/fałsz). Brak klucza – null w wyniku: przy dodaniu
-- czujnika znaczy „wyłączony”, przy zmianie – „bez zmian” (strona sprzed tej migracji nie wyłączy alertu włączonego nową).
create or replace function glebosaurus.sensor_options(p jsonb, p_label text) returns jsonb
language plpgsql immutable set search_path = '' as $$
declare
    v_unknown  text;
    v_interval numeric;
    v_below    int;
    v_clear    int;
    v_count    int;
    v_battery  int;
    v_silent   numeric;
begin
    if p is null or jsonb_typeof(p) <> 'object' then perform glebosaurus.fail('22023', p_label || ': brak ustawień'); end if;
    select string_agg(k, ', ') into v_unknown from jsonb_object_keys(p) k
     where k not in ('enabled', 'readIntervalMinutes', 'wateringBelowPercent', 'wateringClearAbovePercent',
                     'consecutiveReadings', 'lowBatteryPercent', 'lowBatteryAlert', 'silentAfterHours');
    if v_unknown is not null then perform glebosaurus.fail('22023', p_label || ': nieznane ustawienia ' || v_unknown); end if;
    v_interval := glebosaurus.json_num(p, 'readIntervalMinutes', p_label || ': readIntervalMinutes');
    if v_interval is not null and (v_interval < 0.5 or v_interval > 10080) then
        perform glebosaurus.fail('22023', p_label || ': readIntervalMinutes: minimum 0,5');
    end if;
    v_below := coalesce(glebosaurus.json_int(p, 'wateringBelowPercent', p_label || ': wateringBelowPercent'), 25);
    v_clear := coalesce(glebosaurus.json_int(p, 'wateringClearAbovePercent', p_label || ': wateringClearAbovePercent'), 35);
    if v_below not between 0 and 100 or v_clear not between 0 and 100 then
        perform glebosaurus.fail('22023', p_label || ': progi wilgotności muszą mieścić się w 0–100');
    end if;
    if v_clear <= v_below then
        perform glebosaurus.fail('22023', p_label || ': wateringClearAbovePercent musi być większy niż wateringBelowPercent');
    end if;
    v_count := coalesce(glebosaurus.json_int(p, 'consecutiveReadings', p_label || ': consecutiveReadings'), 2);
    if v_count not between 1 and 10 then perform glebosaurus.fail('22023', p_label || ': consecutiveReadings: od 1 do 10'); end if;
    v_battery := coalesce(glebosaurus.json_int(p, 'lowBatteryPercent', p_label || ': lowBatteryPercent'), 18);
    if v_battery not between 0 and 100 then perform glebosaurus.fail('22023', p_label || ': lowBatteryPercent: od 0 do 100'); end if;
    v_silent := coalesce(glebosaurus.json_num(p, 'silentAfterHours', p_label || ': silentAfterHours'), 6);
    if v_silent <= 0 or v_silent > 8760 then perform glebosaurus.fail('22023', p_label || ': silentAfterHours: musi być dodatnie'); end if;
    return jsonb_build_object('enabled', coalesce(glebosaurus.json_bool(p, 'enabled', p_label || ': enabled'), true),
        'readIntervalMinutes', v_interval, 'wateringBelowPercent', v_below, 'wateringClearAbovePercent', v_clear,
        'consecutiveReadings', v_count, 'lowBatteryPercent', v_battery,
        'lowBatteryAlert', glebosaurus.json_bool(p, 'lowBatteryAlert', p_label || ': lowBatteryAlert'),
        'silentAfterHours', v_silent);
end
$$;

-- Jak w 20261116200000_core.sql (funkcja administratora – testy i podgląd strony); zmiana: lowBatteryAlert.
create or replace function glebosaurus.admin_sensor_upsert(p_id text, p_name text, p_mac text, p_options jsonb default '{}')
returns void
language plpgsql set search_path = '' as $$
declare
    v_unknown text;
    v_mac text := upper(replace(replace(p_mac, '-', ':'), '_', ':'));
begin
    select string_agg(k, ', ') into v_unknown from jsonb_object_keys(coalesce(p_options, '{}')) k
     where k not in ('enabled', 'readIntervalMinutes', 'wateringBelowPercent', 'wateringClearAbovePercent',
                     'consecutiveReadings', 'lowBatteryPercent', 'lowBatteryAlert', 'silentAfterHours');
    if v_unknown is not null then perform glebosaurus.fail('22023', 'nieznane ustawienia czujnika: ' || v_unknown); end if;

    insert into glebosaurus.sensors (id, name, mac) values (p_id, p_name, v_mac)
    on conflict (id) do update set name = excluded.name, mac = excluded.mac;

    update glebosaurus.sensors set
        enabled = coalesce((p_options->>'enabled')::boolean, enabled),
        read_interval_minutes = case when p_options ? 'readIntervalMinutes'
            then (p_options->>'readIntervalMinutes')::numeric else read_interval_minutes end,
        watering_below_percent = coalesce((p_options->>'wateringBelowPercent')::int, watering_below_percent),
        watering_clear_above_percent = coalesce((p_options->>'wateringClearAbovePercent')::int, watering_clear_above_percent),
        consecutive_readings = coalesce((p_options->>'consecutiveReadings')::int, consecutive_readings),
        low_battery_percent = coalesce((p_options->>'lowBatteryPercent')::int, low_battery_percent),
        low_battery_alert = coalesce((p_options->>'lowBatteryAlert')::boolean, low_battery_alert),
        silent_after_hours = coalesce((p_options->>'silentAfterHours')::numeric, silent_after_hours),
        updated_at = now()
    where id = p_id;
end
$$;

-- ---------------------------------------------------------------------------------------------------------------------
-- API agentów
-- ---------------------------------------------------------------------------------------------------------------------

-- Jak w 20261124220000_flower_care.sql; zmiana: lowBatteryAlert przy czujniku.
create or replace function public.get_config(p_token text) returns jsonb
language plpgsql security definer set search_path = '' set timezone = 'UTC' as $$
declare
    v_agent glebosaurus.agents := glebosaurus.agent_auth(p_token);
    v_settings glebosaurus.settings;
    v_mail jsonb := null;
begin
    select * into v_settings from glebosaurus.settings;
    if v_agent.can_send_mail then
        v_mail := jsonb_build_object(
            'gmailAddress', v_settings.gmail_address,
            'alertRecipients', to_jsonb(v_settings.alert_recipients),
            'reportRecipients', to_jsonb(v_settings.report_recipients),
            'adminRecipients', to_jsonb(v_settings.admin_recipients));
    end if;
    return jsonb_build_object(
        'protocol', 1,
        'configVersion', v_settings.config_version,
        'agent', jsonb_build_object('name', v_agent.name, 'canSendMail', v_agent.can_send_mail,
                                    'senderPriority', v_agent.sender_priority),
        'settings', jsonb_build_object(
            'timeZone', v_settings.time_zone,
            'readIntervalMinutes', v_settings.read_interval_minutes,
            'scanWindowSeconds', v_settings.scan_window_seconds,
            'reportTimes', to_jsonb(v_settings.report_times),
            'reportCatchUpHours', v_settings.report_catch_up_hours,
            'alertReminderHours', v_settings.alert_reminder_hours,
            'logRetentionDays', v_settings.log_retention_days,
            'alertsMutedUntil', v_settings.alerts_muted_until),
        'mail', v_mail,
        'sensors', coalesce((
            select jsonb_agg(jsonb_build_object(
                'id', s.id, 'name', s.name, 'model', s.model, 'mac', s.mac, 'enabled', s.enabled,
                'readIntervalMinutes', s.read_interval_minutes,
                'wateringBelowPercent', s.watering_below_percent,
                'wateringClearAbovePercent', s.watering_clear_above_percent,
                'consecutiveReadings', s.consecutive_readings,
                'lowBatteryPercent', s.low_battery_percent,
                'lowBatteryAlert', s.low_battery_alert,
                'silentAfterHours', s.silent_after_hours,
                'alertsMutedUntil', s.alerts_muted_until,
                'tuya', case when s.model = 'tuya' then glebosaurus.secret_get('glebosaurus:sensor:' || s.id)::jsonb end) order by s.id)
            from glebosaurus.sensors s where s.archived_at is null), '[]'::jsonb));
end
$$;

-- Jak w 20261116220000_alerts_commands_logs.sql; zmiana: alert „słaba bateria” czujnika z wyłączonym alertem baterii nie
-- powstaje (created = false, alert = null) – tak samo dla nadawcy, który nie zna pola lowBatteryAlert.
create or replace function public.alert_open(p_token text, p_epoch bigint, p_sensor text, p_kind text, p_detail text) returns jsonb
language plpgsql security definer set search_path = '' set timezone = 'UTC' as $$
declare
    v_agent  glebosaurus.agents := glebosaurus.agent_auth(p_token);
    v_alert  glebosaurus.alerts;
    v_sensor glebosaurus.sensors;
begin
    perform glebosaurus.require_notifier(v_agent, p_epoch);
    if p_kind is null or p_kind not in ('NeedsWater', 'LowBattery', 'SensorSilent') then
        perform glebosaurus.fail('22023', 'nieznany rodzaj alertu ' || coalesce(p_kind, '∅'));
    end if;
    select * into v_sensor from glebosaurus.sensors where id = p_sensor;
    if not found then
        perform glebosaurus.fail('22023', 'nie ma czujnika ' || coalesce(p_sensor, '∅'));
    end if;
    if p_detail is null or length(p_detail) not between 1 and 500 then
        perform glebosaurus.fail('22023', 'opis alertu musi mieć od 1 do 500 znaków');
    end if;
    if p_kind = 'LowBattery' and not v_sensor.low_battery_alert then
        return jsonb_build_object('created', false, 'alert', null);
    end if;
    insert into glebosaurus.alerts (sensor_id, kind, detail, opened_at, opened_by)
    values (p_sensor, p_kind, p_detail, glebosaurus.clock(), v_agent.id)
    on conflict (sensor_id, kind) where resolved_at is null do nothing
    returning * into v_alert;
    if found then
        return jsonb_build_object('created', true, 'alert', glebosaurus.alert_json(v_alert));
    end if;
    select * into v_alert from glebosaurus.alerts where sensor_id = p_sensor and kind = p_kind and resolved_at is null;
    return jsonb_build_object('created', false, 'alert', glebosaurus.alert_json(v_alert));
end
$$;

-- ---------------------------------------------------------------------------------------------------------------------
-- API strony
-- ---------------------------------------------------------------------------------------------------------------------

-- Jak w 20261124220000_flower_care.sql; zmiana: lowBatteryAlert przy czujniku.
create or replace function public.owner_sensor(p_id text) returns jsonb
language plpgsql stable security definer set search_path = '' set timezone = 'UTC' as $$
declare
    v_now    timestamptz;
    v_sensor glebosaurus.sensors;
begin
    perform glebosaurus.require_owner();
    v_now := glebosaurus.clock();
    select * into v_sensor from glebosaurus.sensors where id = p_id;
    if not found then perform glebosaurus.fail('22023', 'nie ma czujnika ' || coalesce(p_id, '∅')); end if;
    return jsonb_build_object(
        'serverTime', v_now,
        'sensor', jsonb_build_object(
            'id', v_sensor.id, 'name', v_sensor.name, 'model', v_sensor.model, 'mac', v_sensor.mac, 'enabled', v_sensor.enabled,
            'archivedAt', v_sensor.archived_at,
            'readIntervalMinutes', coalesce(v_sensor.read_interval_minutes, (select read_interval_minutes from glebosaurus.settings)),
            'ownReadInterval', v_sensor.read_interval_minutes is not null,
            'wateringBelowPercent', v_sensor.watering_below_percent,
            'wateringClearAbovePercent', v_sensor.watering_clear_above_percent,
            'consecutiveReadings', v_sensor.consecutive_readings,
            'lowBatteryPercent', v_sensor.low_battery_percent,
            'lowBatteryAlert', v_sensor.low_battery_alert,
            'silentAfterHours', v_sensor.silent_after_hours,
            'productId', case when v_sensor.model = 'tuya'
                              then glebosaurus.secret_get('glebosaurus:sensor:' || v_sensor.id)::jsonb->>'productId' end),
        'last', (select jsonb_build_object('at', r.at, 'moisture', r.moisture, 'temperature', round(r.temp_tenths / 10.0, 1),
                                          'battery', r.battery, 'batteryState', r.battery_state, 'agent', a.name)
                        || glebosaurus.reading_extras(r.light_lux, r.conductivity)
                   from glebosaurus.readings r left join glebosaurus.agents a on a.id = r.agent_id
                  where r.sensor_id = p_id order by r.at desc limit 1),
        'firstAt', (select min(at) from glebosaurus.readings where sensor_id = p_id),
        'holder', (select jsonb_build_object('agent', a.name, 'expiresAt', l.expires_at)
                     from glebosaurus.leases l join glebosaurus.agents a on a.id = l.holder_id
                    where l.resource = 'sensor:' || p_id and l.expires_at > v_now),
        'sightings', coalesce((
            select jsonb_agg(jsonb_build_object('agent', a.name, 'rssi', g.rssi, 'heardAt', g.heard_at,
                                                'lastAttemptAt', g.last_attempt_at, 'lastSuccessAt', g.last_success_at,
                                                'failures', g.consecutive_failures) order by g.rssi desc nulls last, a.name)
              from glebosaurus.sightings g join glebosaurus.agents a on a.id = g.agent_id
             where g.sensor_id = p_id and a.enabled), '[]'::jsonb),
        'alerts', coalesce((
            select jsonb_agg(glebosaurus.alert_json(al) order by al.opened_at)
              from glebosaurus.alerts al where al.sensor_id = p_id and al.resolved_at is null), '[]'::jsonb),
        'others', coalesce((
            select jsonb_agg(jsonb_build_object('id', s.id, 'name', s.name) order by s.name, s.id)
              from glebosaurus.sensors s where s.archived_at is null), '[]'::jsonb));
end
$$;

-- Jak w 20261124220000_flower_care.sql; zmiana: lowBatteryAlert przy czujniku.
create or replace function public.owner_config() returns jsonb
language plpgsql stable security definer set search_path = '' set timezone = 'UTC' as $$
declare
    v_settings glebosaurus.settings;
    v_now timestamptz;
begin
    perform glebosaurus.require_owner();
    v_now := glebosaurus.clock();
    select * into v_settings from glebosaurus.settings;
    return jsonb_build_object(
        'serverTime', v_now,
        'configVersion', v_settings.config_version,
        'settings', jsonb_build_object(
            'timeZone', v_settings.time_zone,
            'readIntervalMinutes', v_settings.read_interval_minutes,
            'scanWindowSeconds', v_settings.scan_window_seconds,
            'reportTimes', to_jsonb(v_settings.report_times),
            'reportCatchUpHours', v_settings.report_catch_up_hours,
            'alertReminderHours', v_settings.alert_reminder_hours,
            'logRetentionDays', v_settings.log_retention_days),
        'mail', jsonb_build_object(
            'gmailAddress', v_settings.gmail_address,
            'alertRecipients', to_jsonb(v_settings.alert_recipients),
            'reportRecipients', to_jsonb(v_settings.report_recipients),
            'adminRecipients', to_jsonb(v_settings.admin_recipients),
            'appPasswordSetAt', (select updated_at from vault.secrets where name = 'glebosaurus:gmail-app-password')),
        'healthchecksSetAt', (select updated_at from vault.secrets where name = 'glebosaurus:healthchecks-ping-url'),
        'sensors', coalesce((
            select jsonb_agg(jsonb_build_object(
                'id', s.id, 'name', s.name, 'model', s.model, 'mac', s.mac, 'enabled', s.enabled, 'archivedAt', s.archived_at,
                'readIntervalMinutes', s.read_interval_minutes,
                'wateringBelowPercent', s.watering_below_percent,
                'wateringClearAbovePercent', s.watering_clear_above_percent,
                'consecutiveReadings', s.consecutive_readings,
                'lowBatteryPercent', s.low_battery_percent,
                'lowBatteryAlert', s.low_battery_alert,
                'silentAfterHours', s.silent_after_hours,
                'createdAt', s.created_at,
                'keySetAt', (select v.updated_at from vault.secrets v where v.name = 'glebosaurus:sensor:' || s.id),
                'hasReadings', exists (select 1 from glebosaurus.readings r where r.sensor_id = s.id))
                order by s.archived_at nulls first, s.name, s.id)
              from glebosaurus.sensors s), '[]'::jsonb),
        'agents', coalesce((
            select jsonb_agg(jsonb_build_object(
                'name', a.name, 'canSendMail', a.can_send_mail, 'senderPriority', a.sender_priority,
                'enabled', a.enabled, 'enrolled', a.token_hash is not null, 'enrolledAt', a.enrolled_at,
                'lastSeenAt', a.last_seen_at, 'createdAt', a.created_at,
                'codeValidUntil', (select max(c.expires_at) from glebosaurus.enrollment_codes c
                                    where c.agent_id = a.id and c.used_at is null and c.expires_at > v_now),
                'status', glebosaurus.agent_status_view(a.last_status)) order by a.name)
              from glebosaurus.agents a), '[]'::jsonb));
end
$$;

-- Jak w 20261121230000_safe_update.sql; zmiana: lowBatteryAlert (brak – wyłączony).
create or replace function public.owner_sensor_add(p_version bigint, p_id text, p_name text, p_credentials jsonb, p_options jsonb)
returns jsonb
language plpgsql security definer set search_path = '' set timezone = 'UTC' as $$
declare
    v_credentials jsonb;
    v_options     jsonb;
begin
    perform glebosaurus.require_owner();
    perform glebosaurus.require_config_version(p_version);
    if p_id is null or p_id !~ '^[a-z0-9][a-z0-9_-]{0,39}$' then
        perform glebosaurus.fail('22023', 'czujnik: id – małe litery, cyfry, „_” i „-” (do 40 znaków, na początku litera albo cyfra)');
    end if;
    if exists (select 1 from glebosaurus.sensors where id = p_id) then
        perform glebosaurus.fail('22023', 'czujnik ' || p_id || ': id występuje więcej niż raz (jest już taki czujnik – także w archiwum)');
    end if;
    v_credentials := glebosaurus.normalize_credentials(p_credentials);
    v_options := glebosaurus.sensor_options(coalesce(p_options, '{}'), 'czujnik ' || p_id);
    perform glebosaurus.require_unique_device(p_id, v_credentials);

    insert into glebosaurus.sensors (id, name, mac, enabled, read_interval_minutes, watering_below_percent,
                                     watering_clear_above_percent, consecutive_readings, low_battery_percent, low_battery_alert,
                                     silent_after_hours)
    values (p_id, glebosaurus.sensor_name(p_name, p_id), v_credentials->>'mac', (v_options->>'enabled')::boolean,
            (v_options->>'readIntervalMinutes')::numeric, (v_options->>'wateringBelowPercent')::int,
            (v_options->>'wateringClearAbovePercent')::int, (v_options->>'consecutiveReadings')::int,
            (v_options->>'lowBatteryPercent')::int, coalesce((v_options->>'lowBatteryAlert')::boolean, false),
            (v_options->>'silentAfterHours')::numeric);
    perform glebosaurus.secret_put('glebosaurus:sensor:' || p_id, v_credentials::text);
    update glebosaurus.settings set updated_at = now() where id;
    return jsonb_build_object('configVersion', (select config_version from glebosaurus.settings), 'mac', v_credentials->>'mac');
end
$$;

-- Jak w 20261124220000_flower_care.sql; zmiana: lowBatteryAlert (brak – wyłączony).
create or replace function public.owner_sensor_add_flower_care(p_version bigint, p_id text, p_name text, p_mac text, p_options jsonb)
returns jsonb
language plpgsql security definer set search_path = '' set timezone = 'UTC' as $$
declare
    v_mac     text := glebosaurus.normalize_mac(p_mac);
    v_options jsonb;
begin
    perform glebosaurus.require_owner();
    perform glebosaurus.require_config_version(p_version);
    if p_id is null or p_id !~ '^[a-z0-9][a-z0-9_-]{0,39}$' then
        perform glebosaurus.fail('22023', 'czujnik: id – małe litery, cyfry, „_” i „-” (do 40 znaków, na początku litera albo cyfra)');
    end if;
    if exists (select 1 from glebosaurus.sensors where id = p_id) then
        perform glebosaurus.fail('22023', 'czujnik ' || p_id || ': id występuje więcej niż raz (jest już taki czujnik – także w archiwum)');
    end if;
    if v_mac is null then
        perform glebosaurus.fail('22023', 'czujnik ' || p_id || ': adres MAC, np. 5C:85:7E:14:78:3C (podaje go glebosaurus scan)');
    end if;
    v_options := glebosaurus.sensor_options(coalesce(p_options, '{}'), 'czujnik ' || p_id);
    perform glebosaurus.require_unique_device(p_id, jsonb_build_object('mac', v_mac));

    insert into glebosaurus.sensors (id, name, model, mac, enabled, read_interval_minutes, watering_below_percent,
                                     watering_clear_above_percent, consecutive_readings, low_battery_percent, low_battery_alert,
                                     silent_after_hours)
    values (p_id, glebosaurus.sensor_name(p_name, p_id), 'flower_care', v_mac, (v_options->>'enabled')::boolean,
            (v_options->>'readIntervalMinutes')::numeric, (v_options->>'wateringBelowPercent')::int,
            (v_options->>'wateringClearAbovePercent')::int, (v_options->>'consecutiveReadings')::int,
            (v_options->>'lowBatteryPercent')::int, coalesce((v_options->>'lowBatteryAlert')::boolean, false),
            (v_options->>'silentAfterHours')::numeric);
    update glebosaurus.settings set updated_at = now() where id;
    return jsonb_build_object('configVersion', (select config_version from glebosaurus.settings), 'mac', v_mac);
end
$$;

-- Jak w 20261121140000_owner_config.sql; zmiana: lowBatteryAlert (brak – bez zmian).
create or replace function public.owner_sensor_update(p_version bigint, p_id text, p_name text, p_options jsonb) returns jsonb
language plpgsql security definer set search_path = '' set timezone = 'UTC' as $$
declare
    v_sensor  glebosaurus.sensors;
    v_options jsonb;
begin
    perform glebosaurus.require_owner();
    perform glebosaurus.require_config_version(p_version);
    select * into v_sensor from glebosaurus.sensors where id = p_id;
    if not found then perform glebosaurus.fail('22023', 'nie ma czujnika ' || coalesce(p_id, '∅')); end if;
    v_options := glebosaurus.sensor_options(coalesce(p_options, '{}'), 'czujnik ' || p_id);
    if v_sensor.archived_at is not null and (v_options->>'enabled')::boolean then
        perform glebosaurus.fail('22023', 'czujnik ' || p_id || ' jest w archiwum – najpierw go przywróć');
    end if;
    update glebosaurus.sensors set
        name = glebosaurus.sensor_name(p_name, p_id), enabled = (v_options->>'enabled')::boolean,
        read_interval_minutes = (v_options->>'readIntervalMinutes')::numeric,
        watering_below_percent = (v_options->>'wateringBelowPercent')::int,
        watering_clear_above_percent = (v_options->>'wateringClearAbovePercent')::int,
        consecutive_readings = (v_options->>'consecutiveReadings')::int,
        low_battery_percent = (v_options->>'lowBatteryPercent')::int,
        low_battery_alert = coalesce((v_options->>'lowBatteryAlert')::boolean, low_battery_alert),
        silent_after_hours = (v_options->>'silentAfterHours')::numeric,
        updated_at = now()
     where id = p_id;
    return jsonb_build_object('configVersion', (select config_version from glebosaurus.settings));
end
$$;

-- ---------------------------------------------------------------------------------------------------------------------
-- Uprawnienia (funkcja zachowuje swoje przy create or replace; jak w poprzednich migracjach – na wszelki wypadek)
-- ---------------------------------------------------------------------------------------------------------------------

revoke all on all functions in schema glebosaurus from public, anon, authenticated, service_role;
