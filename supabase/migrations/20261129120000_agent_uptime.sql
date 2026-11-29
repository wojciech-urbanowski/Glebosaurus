-- Glebosaurus: czasy pracy w sygnale życia (docs/ARCHITEKTURA.md, zasady 3, 12 i 13). Telefon i Raspberry Pi wysyłają w
-- każdym agent_sync, od ilu sekund działa urządzenie (bootedSecondsAgo) i program agenta (agentStartedSecondsAgo), a telefon
-- także, od ilu sekund jest na baterii albo na ładowarce (powerChangedSecondsAgo). Nadawca pokazuje je w raporcie (sekcja
-- „Urządzenia”), a strona właściciela przy agentach. Lista agentów (agent_sync, owner_*) oddaje tylko pola przepuszczone przez
-- agent_status_view, więc nowe pola wymagają tej migracji; agent_sync i funkcje owner_* się nie zmieniają.

-- agent_status_view jak w 20261120120000_agent_cpu_temperature.sql; jedyna zmiana: trzy pola czasów pracy (pełne sekundy).
create or replace function glebosaurus.agent_status_view(p_status jsonb) returns jsonb
language sql immutable set search_path = '' as $$
    select case
        when jsonb_typeof(p_status) = 'object' and jsonb_typeof(p_status->'version') = 'string'
             and jsonb_typeof(p_status->'platform') = 'string' then
            jsonb_strip_nulls(jsonb_build_object(
                'version', left(p_status->>'version', 40),
                'platform', left(p_status->>'platform', 20),
                'ble', case when jsonb_typeof(p_status->'ble') = 'string' then left(p_status->>'ble', 100) end,
                'batteryPercent', round(glebosaurus.json_number(p_status->'batteryPercent', 0, 100))::int,
                'batteryTemperatureCelsius', round(glebosaurus.json_number(p_status->'batteryTemperatureCelsius', -50, 150), 1),
                'cpuTemperatureCelsius', round(glebosaurus.json_number(p_status->'cpuTemperatureCelsius', -50, 150), 1),
                'charging', case when jsonb_typeof(p_status->'charging') = 'boolean' then (p_status->>'charging')::boolean end,
                'network', case when jsonb_typeof(p_status->'network') = 'string'
                                     and p_status->>'network' in ('wifi', 'cellular', 'ethernet', 'other')
                                then p_status->>'network' end,
                'wifiDbm', round(glebosaurus.json_number(p_status->'wifiDbm', -126, 0))::int,
                'thermalStatus', case when jsonb_typeof(p_status->'thermalStatus') = 'string'
                                           and p_status->>'thermalStatus' in ('none', 'light', 'moderate', 'severe',
                                                                              'critical', 'emergency', 'shutdown')
                                      then p_status->>'thermalStatus' end,
                'bootedSecondsAgo', floor(glebosaurus.json_number(p_status->'bootedSecondsAgo', 0, 10000000000))::bigint,
                'agentStartedSecondsAgo', floor(glebosaurus.json_number(p_status->'agentStartedSecondsAgo', 0, 10000000000))::bigint,
                'powerChangedSecondsAgo', floor(glebosaurus.json_number(p_status->'powerChangedSecondsAgo', 0, 10000000000))::bigint))
    end
$$;

-- ---------------------------------------------------------------------------------------------------------------------
-- Uprawnienia (funkcja zachowuje swoje przy create or replace; jak w poprzednich migracjach – na wszelki wypadek)
-- ---------------------------------------------------------------------------------------------------------------------

revoke all on all functions in schema glebosaurus from public, anon, authenticated, service_role;
