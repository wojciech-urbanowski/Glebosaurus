# Glebosaurus

Bezobsługowy monitor czujników gleby Tuya BLE (ATLO SMS1 i zgodne) i Xiaomi Flower Care (HHCCJCY01 – także światło i
żyzność gleby): agenci na Windows 11, Androidzie i Raspberry Pi czytają czujniki przez Bluetooth, odczyty trafiają do
chmury Supabase (darmowy plan), a jeden z agentów wysyła mailem przez Gmail alerty „czas podlać”, „słaba bateria”, „brak
odczytów” i raporty o stałych porach – z wykresem ostatnich 3 dób, pisane pod ekran telefonu. Bez konta Tuya (czujniki
Tuya paruje się lokalnie, Flower Care w ogóle nie wymaga parowania), bez własnego serwera i bez opłat.

Dokumenty: [docs/ARCHITEKTURA.md](docs/ARCHITEKTURA.md) – jak to jest zbudowane i dlaczego ·
[docs/ROADMAP.md](docs/ROADMAP.md) – stan i plan · [docs/HISTORIA.md](docs/HISTORIA.md) – dziennik prób na sprzęcie i
decyzji · [CLAUDE.md](CLAUDE.md) – kontekst dla pracy nad kodem z asystentem AI.

## Jak to działa

```
czujniki BLE ──► agenci (Windows / Android / Raspberry Pi) ──► Supabase ──► nadawca maili ──► Gmail ──► telefon
                 każdy czyta czujniki, które słyszy              konfiguracja, odczyty, alerty, sekrety (Vault)
```

- **Agent** to program `glebosaurus run` (na Windows – usługa bez okna, na telefonie – aplikacja w tle). Czyta czujniki,
  które słyszy, i wysyła odczyty do chmury; lokalna baza SQLite jest buforem na czas bez sieci. Czujnik przyjmuje jedno
  połączenie naraz, więc agenci dzielą się czujnikami przez dzierżawy w chmurze.
- **Nadawca** – jeden z agentów z rolą nadawcy (np. komputer stale włączony) – liczy alerty z odczytów wszystkich agentów
  i wysyła maile, każdy najwyżej raz. Kandydatów na nadawcę może być kilku (priorytety); maili nie wysyła telefon.
- **Właściciel** konfiguruje wszystko na **stronie w chmurze** (GitHub Pages, logowanie hasłem i kodem TOTP): czujniki,
  progi, raporty, pocztę, agentów (jednorazowe kody rejestracji); z własnego komputera tylko zakłada schemat bazy i nadaje
  sobie dostęp (`glebosaurus cloud …`). Agenci przejmują zmiany sami, w ciągu ok. minuty.
- **Panel WWW** (opcjonalnie, na agencie w sieci domowej): stan wszystkich czujników, wykresy całej historii, odczyt i raport
  na żądanie.

Stan: wersja 0.4.0; agent pracuje na co dzień na Windows 11, Androidzie i Raspberry Pi (nadawca maili bez Bluetooth),
właściciel ma stronę w chmurze (GitHub Pages, logowanie z TOTP); czujnik Xiaomi Flower Care – od 0.4.0 (odczyt sprawdzony
na Windows); **niesprawdzone:** czytanie czujników na Raspberry Pi, Flower Care na telefonie i w dłuższej pracy, parowanie
zdalne przy czujniku, kalibracja wilgotności – szczegóły w [ROADMAP](docs/ROADMAP.md).

## Czego potrzeba

- **Czujniki gleby Tuya BLE** – sprawdzone na ATLO SMS1 (produkt Tuya `gvygg3m8`, „SGS01”); w kodzie jest też profil
  `ojzlzzsw` (niesprawdzony) – i/lub **Xiaomi / HHCC Flower Care** (HHCCJCY01, „Mi Flora”, bateria CR2032): wilgotność,
  światło, żyzność (przewodność gleby) i temperatura powietrza przy roślinie, bez parowania.
- **Agent z Bluetooth LE** w zasięgu czujników (zwykle kilka metrów, zależy od ułożenia czujnika): komputer z Windows 11
  albo telefon z Androidem 10+ (Raspberry Pi – później, ROADMAP 2.3b). Kilku agentów pokrywa większy teren.
- **Nadawca maili** – agent z rolą nadawcy, najlepiej pracujący bez przerwy: komputer z Windows albo Raspberry Pi z
  64-bitowym Raspberry Pi OS, który nie musi stać przy czujnikach (niżej, „Raspberry Pi: nadawca maili”).
- **Konto Supabase** (darmowy plan wystarcza) – jeden projekt na dane; drugi, próbny, przydaje się do testów.
- **Konto Gmail** do wysyłki, z weryfikacją dwuetapową i [hasłem aplikacji](https://myaccount.google.com/apppasswords) –
  najlepiej osobne konto tylko do tego (hasło aplikacji daje pełny dostęp do skrzynki).
- Opcjonalnie [healthchecks.io](https://healthchecks.io) (darmowe) – mail, gdy nadawca zamilknie.

## Pierwsze uruchomienie

Polecenia zakładają program `glebosaurus` (na Windows z instalacji – `%LOCALAPPDATA%\Glebosaurus\app\glebosaurus.exe`;
z kodu źródłowego: `dotnet run --project src/Glebosaurus.Agent -f net11.0-windows10.0.19041.0 -- <polecenie> …`, na
Linuksie `-f net11.0`). Pliki właściciela – plik administratora i klucze czujników z `pair` – trzymaj w jednym prywatnym
katalogu (w repozytorium: `local/`, wykluczony z gita).

### 1. Projekt Supabase i plik administratora

1. Załóż projekt na [supabase.com](https://supabase.com) (plan Free, region najbliżej Ciebie); zapamiętaj hasło bazy.
2. Skopiuj [examples/cloud-admin.json](examples/cloud-admin.json) jako `cloud-admin.json` i wpisz adres projektu
   (`https://<id>.supabase.co`), klucz publikowalny (`sb_publishable_…`), hasło bazy i – gdy region jest inny niż Central EU
   (Frankfurt) – adres poolera sesji (Connect → Session pooler).
3. Załóż schemat bazy (każde polecenie `cloud …` bez `--confirm` tylko pokazuje plan):

   ```powershell
   glebosaurus cloud migrate --admin cloud-admin.json --confirm
   ```

Plik administratora to sekret: hasło bazy otwiera wszystkie dane i sekrety w chmurze. Nie kopiuj go na agentów (wyjątek:
jeden agent z kopią zapasową – niżej).

### 2. Strona w chmurze i konfiguracja

1. Włącz stronę i nadaj sobie dostęp – niżej, „Strona w chmurze” (konto w Supabase Auth, logowanie z TOTP,
   `cloud owner`).
2. Na stronie → **Konfiguracja**: strefa czasowa i pory raportów, **Poczta** (konto Gmail, odbiorcy alertów i raportów,
   hasło aplikacji – strona je tylko zapisuje), opcjonalnie **Strażnik** (adres sygnału healthchecks.io; sprawdzenie
   „Simple”: Period 5 min, Grace 25 min).

### 3. Agent

1. Na stronie → Konfiguracja → Agenci → **Nowy agent**: nazwa i rola (nadawca z priorytetem – 1 najważniejszy – albo tylko
   zbieranie); strona pokaże jednorazowy kod rejestracji (ważny 24 h) i kod QR dla telefonu. To samo z wiersza poleceń:

   ```powershell
   glebosaurus cloud agent --admin cloud-admin.json --name dom --sender-priority 1 --confirm
   ```

2. Na urządzeniu agenta: plik `glebosaurus.config.json` z [examples/glebosaurus.config.json](examples/glebosaurus.config.json)
   (adres projektu i klucz publikowalny – bez hasła bazy), rejestracja i praca:

   ```powershell
   glebosaurus enroll --config glebosaurus.config.json     # bez --code pyta o kod, nie pokazując go
   glebosaurus run --config glebosaurus.config.json
   ```

   Na Windows zamiast `run` z konsoli zainstaluj usługę (niżej), na telefonie – aplikację (niżej, „Android”), na Raspberry
   Pi – usługę systemd (niżej, „Raspberry Pi”).
3. Gdy działa nadawca: Konfiguracja → Poczta → **„Wyślij próbny mail”** (sprawdza hasło aplikacji i dostarczenie).

### 4. Czujniki

Na stronie → Konfiguracja → Czujniki → **„Sparuj czujnik zdalnie”** przez agenta na Windows w zasięgu czujnika albo
parowanie lokalne poleceniem `pair` i **„Dodaj czujnik z pliku klucza”** (niżej, „Nowy czujnik”); czujnik Xiaomi Flower
Care – **„Dodaj czujnik Xiaomi Flower Care”** z samym adresem MAC (niżej). Pierwsze odczyty pojawiają się, gdy agent
usłyszy czujnik (nasłuch co 4 min), pierwszy raport – o najbliższej porze raportu.

## Windows: instalacja jako usługa

Wydania są na GitHubie: paczka samodzielna `Glebosaurus-<wersja>-win-x64.zip` (z .NET – nic więcej nie trzeba
instalować), skrypt `install-windows.ps1` i `SHA256SUMS`. Instalacja działa na koncie użytkownika, bez administratora
(Windows PowerShell 5.1 albo PowerShell 7):

```powershell
$s = "$env:TEMP\glebosaurus-install.ps1"
Invoke-WebRequest https://github.com/wojciech-urbanowski/Glebosaurus/releases/latest/download/install-windows.ps1 -OutFile $s -UseBasicParsing
powershell -NoProfile -ExecutionPolicy Bypass -File $s
```

Uruchamiaj go w zwykłym oknie PowerShell (menu Start: Windows PowerShell albo Terminal), nie w terminalu wbudowanym w
aplikację z pakietu Windows (np. z Microsoft Store): Windows przekierowuje jej zapisy w `%LOCALAPPDATA%` do prywatnej kopii
pakietu, której Harmonogram nie widzi – skrypt to wykrywa i przerywa.

Skrypt:

- pobiera najnowsze wydanie, sprawdza skrót SHA-256 i rozpakowuje program do `%LOCALAPPDATA%\Glebosaurus\app`;
- przy pierwszej instalacji zostawia w `%LOCALAPPDATA%\Glebosaurus\data` wzór `glebosaurus.config.example.json` – skopiuj
  go jako `glebosaurus.config.json`, uzupełnij sekcję `cloud`, zarejestruj agenta (`enroll --config …` – skrypt wypisuje
  gotowe polecenie) i uruchom usługę: `Start-ScheduledTask Glebosaurus`. Bez konfiguracji albo bez rejestracji usługa nie
  startuje;
- rejestruje zadanie Harmonogramu „Glebosaurus”: przy zalogowaniu (i co godzinę, gdyby usługa nie działała) uruchamia
  `app\glebosaurus-service.exe` – bez okna, także na baterii, bez limitu czasu pracy;
- usługa uruchamia agenta (`glebosaurus run` z konfiguracją z `data\`), podnosi go po awarii (po 1, 2, 5, potem co 15 min) i
  przy starcie oraz codziennie o 03:30 sprawdza wydania. Nowszą wersję instaluje ten sam skrypt z nowego wydania: czyste
  zatrzymanie agenta (po bieżącym odczycie), podmiana `app\` (poprzednia wersja zostaje w `app.old\`), start nowej.
  Nieudana aktualizacja nie zostawia agenta wyłączonego – wraca dotychczasowa wersja, a ta sama nowa wersja czeka dobę na
  kolejną próbę.

Ponowne uruchomienie skryptu aktualizuje usługę do najnowszego wydania albo naprawia instalację (rejestracja zadania, start).
`-Version 0.2.1` instaluje konkretną wersję (także starszą), `-NoStart` nie uruchamia usługi od razu, `-Uninstall`
odinstalowuje (dane zostają; z `-RemoveData` znikają też one). Ustawienia (repozytorium, nazwa zadania, pora sprawdzania,
`autoUpdate`) skrypt zapamiętuje w `%LOCALAPPDATA%\Glebosaurus\install.json`.

| Co | Gdzie / jak |
|---|---|
| Dziennik agenta | `data\logs\glebosaurus-RRRRMMDD.log` (ten sam, który idzie mailem do administratora) |
| Dziennik usługi: starty, awarie, aktualizacje | `data\logs\service-RRRRMMDD.log`; ostatnia aktualizacja: `updates\install-last.log` |
| Czyste zatrzymanie | `& "$env:LOCALAPPDATA\Glebosaurus\app\glebosaurus.exe" stop` – usługa wraca przy logowaniu, najpóźniej po godzinie (strażnik w zadaniu) albo od razu: `Start-ScheduledTask Glebosaurus` |
| Wyłączenie na dłużej | `Disable-ScheduledTask Glebosaurus`, potem `stop`; powrót: `Enable-ScheduledTask Glebosaurus` |

Na jednym koncie działa naraz jeden agent: `run` z konsoli obok usługi od razu się kończy (kod 4), a usługa ponawia start co
5 min, dopóki działa inny. Nie zatrzymuj usługi przez `Stop-ScheduledTask` ani zabijając proces – zabicie w trakcie
rozłączania z czujnikiem potrafi zawiesić następny odczyt; do tego jest `glebosaurus stop`.

## Nowy czujnik: parowanie zdalne ze strony w chmurze

Strona w chmurze → Konfiguracja → Czujniki → **„Sparuj czujnik zdalnie”**: wybierz agenta na komputerze z Windows w
zasięgu czujnika, wpisz id (i nazwę) i zacznij. Strona najpierw czeka, aż agent odbierze polecenie (synchronizuje się co
ok. 1,5 min), i dopiero gdy agent zgłosi działający skan, pokazuje **„Włóż teraz baterie do czujnika”** z odliczaniem.
Agent na czas parowania wstrzymuje odczyty, zapisuje klucz w chmurze (Vault) **zanim** wyśle go do czujnika, przypisuje go
i sprawdza odczytem; po sukcesie czujnik od razu jest w konfiguracji. Przy kilku niesparowanych czujnikach w zasięgu
strona poda ich adresy – wpisz MAC właściwego i spróbuj jeszcze raz. Przerwane parowanie (albo reset przyciskiem
istniejącego czujnika – to samo id) używa zapisanego klucza. Na razie paruje tylko agent na Windows (Linux po fazie 2.3b,
Android później).

## Nowy czujnik: parowanie lokalne

Bez konta i aplikacji Tuya: `pair` sam wymyśla `deviceId` i 6-bajtowy klucz, zapisuje je w czujniku przez BLE i sprawdza na
nowym połączeniu. Po włożeniu baterii czujnik nadaje jako niesparowany tylko ok. 20 s, dlatego **skan rusza pierwszy** –
uruchom polecenie, a baterie włóż dopiero po komunikacie „Czekam na czujnik”:

```powershell
glebosaurus pair --id monstera --name "Monstera w salonie" --confirm-bind
```

Polecenie zapisuje klucz w `monstera.credentials.json` w bieżącym katalogu (albo `--credentials PLIK`; zrób kopię
zapasową – bez niej czujnik trzeba resetować). Potem strona w chmurze → Konfiguracja → Czujniki → **„Dodaj czujnik z
pliku klucza”** – klucz trafia do chmury (Vault i jej kopia zapasowa), a agenci przejmą czujnik sami. Identyfikator: małe
litery, cyfry, „_” i „-”.

Przerwane parowanie wznawia się tym samym poleceniem (ten sam klucz). Gdy w zasięgu jest kilka niesparowanych czujników,
polecenie nie zgaduje – wymaga `--mac`. Sparowany czujnik znika z aplikacji Smart Life; reset przyciskiem przywraca stan
fabryczny. Tuż po przypisaniu czujnik reklamuje się rzadko, więc weryfikacja potrafi potrwać do ok. 30 s (limit 90 s).

**Wymiana baterii nie kasuje przypisania** – wystarczy włożyć nowe baterie, agenci czytają czujnik dalej. Przypisanie
kasuje dopiero **reset przyciskiem**: wtedy „Sparuj czujnik zdalnie” z tym samym id (klucz jest w chmurze) albo
`pair --id <to samo id> --confirm-bind` przy pliku klucza (skan rusza pierwszy), zresetuj czujnik i włóż baterie – użyty
zostanie zapisany klucz. Agent, który trafi na niesparowany czujnik, zapisuje w
dzienniku dokładnie to polecenie.

**Czujnik zostawiony w Smart Life** też da się czytać – kluczem z chmury Tuya (`deviceId`, `localKey`, `uuid`, np. z
narzędzi Tuya IoT): zapisz go w pliku JSON jak z `pair` – `{ "mac": "…", "uuid": "…", "deviceId": "…", "localKey": "…",
"productId": "gvygg3m8" }` – i dodaj na stronie („Dodaj czujnik z pliku klucza”). Adres MAC ustalisz poleceniem
`glebosaurus scan --verbose` (po UUID Tuya z reklamy). Uwaga: nasze odczyty kasują zapisane w czujniku rekordy, więc Smart Life traci od tej
pory ich historię, a telefon z otwartą aplikacją blokuje odczyt.

## Nowy czujnik: Xiaomi Flower Care

Czujnik Xiaomi / HHCC Flower Care (HHCCJCY01) nie ma parowania ani klucza – agenci rozpoznają go po adresie MAC. Wyjmij
izolację spod baterii (dioda mrugnie), wbij czujnik w ziemię co najmniej do znaczka na obudowie i odczytaj jego adres
na komputerze w zasięgu:

```powershell
glebosaurus scan --seconds 30
```

Polecenie wypisuje czujniki Flower Care osobno („Xiaomi Flower Care (adres MAC do dodania czujnika na stronie)”); na
telefonie ten sam adres pokazuje podgląd zasięgu. Potem strona w chmurze → Konfiguracja → Czujniki → **„Dodaj czujnik
Xiaomi Flower Care (po adresie MAC)”**: adres, id i nazwa. Gdy czujnik się zepsuje, „Nowy adres MAC” przy tej samej
roślinie zachowuje historię pod tym samym id.

Co mierzy: wilgotność gleby (jej skala różni się od czujników Tuya – próg podlania najlepiej ustawić po kilku dniach
obserwacji), **światło** w luksach, **żyzność** – przewodność gleby w µS/cm (spada też, gdy gleba wysycha) – i temperaturę
w główce nad ziemią (temperatura powietrza przy roślinie), a do tego baterię. Czujnik zapisuje rekord co godzinę i trzyma
historię w pamięci; agent przy każdym połączeniu bierze tylko rekordy nowsze niż ostatni odczyt w bazie (najwyżej 10 dób),
więc noc z wyłączonym komputerem nie zostawia dziury na wykresie. Historii nie kasuje – zostaje też dla aplikacji Flower
Care, ale telefon z otwartą aplikacją blokuje odczyt (czujnik przyjmuje jedno połączenie naraz). Połączenie trwa kilka
sekund. Światło i żyzność widać na pulpicie, w mailach (pod paskiem wilgotności) i na stronie czujnika (osobny wykres);
alertów dla nich na razie nie ma.

## Konfiguracja

| Plik | Kto i gdzie | Zawiera | Sekret? |
|---|---|---|---|
| `cloud-admin.json` ([wzór](examples/cloud-admin.json)) | właściciel, jego komputer | adres projektu, klucz publikowalny, hasło bazy | **tak** – klucz do całej chmury |
| `*.credentials.json` (z `pair`) | właściciel | klucz lokalny czujnika (na stronę: „Dodaj czujnik z pliku klucza”) | **tak** |
| `glebosaurus.config.json` ([wzór](examples/glebosaurus.config.json)) | każdy agent | adres projektu i klucz publikowalny, baza, retencja, dziennik, panel WWW, kopia zapasowa, `"bluetooth": false` (agent bez radia) | nie |
| `glebosaurus-cloud.token`, `glebosaurus-cloud-config.bin` | agent, obok jego konfiguracji | token agenta, kopia konfiguracji z chmury (z kluczami Tuya) – chronione DPAPI (Windows) / prawami 600 (Linux) | **tak** – nie kopiuj na inne urządzenia |

Wspólna konfiguracja (strefa, odstęp odczytów, raporty, poczta, czujniki i progi, agenci, strażnik) żyje w chmurze i
zmienia się na stronie w chmurze (Konfiguracja); agenci przejmują zmiany sami. Plik agenta odrzuca ustawienia, które
należą do chmury (`sensors`, `mail`, `reports`, `alerts`, `readIntervalMinutes`, `scanWindowSeconds`) – zamiast pomijać
je po cichu. Odstęp odczytów zmienisz też z wiersza poleceń:

```powershell
glebosaurus cloud settings --admin cloud-admin.json                                       # wspólne ustawienia
glebosaurus cloud settings --admin cloud-admin.json --read-interval 125 --confirm         # odczyt co 2 h 5 min
```

### Agenci

```powershell
glebosaurus cloud agent --admin cloud-admin.json                                          # lista agentów
glebosaurus cloud agent --admin cloud-admin.json --name dom --sender-priority 2 --confirm # zmiana roli (bez ponownej rejestracji)
glebosaurus cloud agent --admin cloud-admin.json --name dom --revoke --confirm            # odcięcie (zgubione urządzenie, wyciek tokenu)
```

Zmianę roli działający agent przejmuje w ciągu ok. minuty. Odcięcie unieważnia token od razu i kasuje niewykorzystane kody
tego agenta; jego czujniki przejmą inni po wygaśnięciu dzierżaw (najwyżej ok. 32 min). Z powrotem: nowy kod, `enroll`,
restart agenta. Bez sieci agent startuje z kopii konfiguracji i czyta czujniki do końca dzierżaw; odczyty czekają w
lokalnej bazie i trafiają do chmury po powrocie sieci.

## Polecenia

```powershell
glebosaurus run --config glebosaurus.config.json        # praca ciągła; dziennik w logs/ obok pliku konfiguracji
glebosaurus enroll --config glebosaurus.config.json     # rejestracja agenta kodem od właściciela
glebosaurus stop                                        # czysto zatrzymuje działającego agenta i usługę (Windows; Linux: sudo systemctl stop glebosaurus)
glebosaurus web-password --config glebosaurus.config.json  # hasło i certyfikat panelu WWW (panel działa w ramach run)
glebosaurus pair --id ID --confirm-bind                 # nowy czujnik lokalnie (skan rusza pierwszy); potem plik klucza na stronę
glebosaurus mail-preview --out mail-preview             # przykładowe maile (HTML i tekst) do obejrzenia, niczego nie wysyła
glebosaurus cloud migrate|settings|agent|owner|web-link|backup --admin cloud-admin.json …   # właściciel chmury
glebosaurus scan --seconds 15 --verbose                 # diagnostyka: czujniki Tuya i Flower Care w zasięgu, z mocą sygnału
glebosaurus read --credentials monstera.credentials.json             # diagnostyka: jednorazowy odczyt jednego czujnika Tuya
glebosaurus read --mac 5C:85:7E:14:78:3C [--verbose]                 # diagnostyka: odczyt czujnika Flower Care z historią
glebosaurus listen --credentials monstera.credentials.json --out listen.log  # diagnostyka: wszystkie ramki czujnika
```

Pełny opis: `glebosaurus --help`. Kody wyjścia: 0 sukces, 1 błąd, 2 nie znaleziono czujnika, 3 czujnik niesparowany albo
brak danych, 4 agent już działa, 130 przerwano. `read` i `listen` łączą się z czujnikiem – zatrzymaj wcześniej agenta, który
może go czytać, i zamknij Smart Life (czujnik przyjmuje jedno połączenie naraz).

## Odczyty, alerty i maile

**Odczyty.** (Czujnik Flower Care – wyżej, „Nowy czujnik: Xiaomi Flower Care”.) ATLO SMS1 zapisuje pomiar co godzinę i przy każdym połączeniu, a przy połączeniu oddaje całą zaległą serię i ją
kasuje. Agent zapisuje te zaległe pomiary z czasem czujnika, a najnowszy traktuje jako stan bieżący – dlatego domyślny
odstęp odczytów to **2 h 5 min** (`readIntervalMinutes`): wykres i alerty mają dane godzinowe, a bateria – mniej połączeń.
Agent nasłuchuje reklam BLE i każdy należny czujnik, który się pojawi, czyta od razu (czujnik poza zasięgiem nie opóźnia
pozostałych); `scanWindowSeconds` (domyślnie 60 s) to łączny czas nasłuchu. Czujnik, który nie odpowiada, jest ponawiany z
rosnącym odstępem (2, 5, potem co 10 min – każda próba, która doszła do połączenia, kosztuje baterię czujnika). Połączenie trwa ok. 14–17 s plus ok. 1,1 s na każdy zaległy rekord.

**Zasięg.** W dzienniku przy każdym odczycie jest poziom sygnału („sygnał -77 dBm”). Odczyty udają się zwykle przy
−75…−81 dBm (na Androidzie nawet ok. −93 dBm); przy ok. −94 dBm czujnika nie słychać. Poziom zależy od ułożenia czujnika
(nawet 14 dB różnicy w tej samej doniczce), nie od ziemi; `glebosaurus scan` pokazuje średnią i zakres dla każdego
urządzenia, a telefon – podgląd na żywo. Każdy agent czyta tylko czujniki, które słyszy; czujnik słyszany przez kilku
agentów czyta ten, który słyszy go najlepiej.

**Alerty:** „czas podlać” (wilgotność poniżej progu przez kilka odczytów z rzędu, wygasa dopiero powyżej progu wygaszenia),
„brak odczytów” (żadnego odczytu dłużej niż ustawiony czas, domyślnie 6 h – liczone też za czas, gdy
nadawca był wyłączony; po jego starcie i po uśpieniu jest jednak 30 min na odczyty, zanim taki alert powstanie) i –
tylko gdy włączysz go przy czujniku na stronie w chmurze – „słaba bateria”. Ten jest domyślnie wyłączony: wskazanie
baterii to szacunek zaniżany pod obciążeniem radia (czujniki tygodniami działają przy kilkunastu procentach), a czujnik,
który naprawdę padnie, i tak da „brak odczytów”. Próg słabej baterii działa zawsze – podświetla baterię na pulpicie, na
stronie czujnika i w raporcie. Mail o
nowych alertach idzie od razu (kilka naraz w jednej wiadomości), przypomnienie co ustawioną liczbę godzin. Raporty o
porach z konfiguracji; spóźniony raport (np. nadawca był wyłączony) jest nadrabiany w ustawionym oknie (domyślnie 3 h). Wilgotność z tanich
czujników wymaga kalibracji – domyślne progi (25% / 35%) są tylko punktem wyjścia.

**Maile** są pisane z myślą o telefonie: HTML to jedna wąska kolumna (do 480 px) z kartą na czujnik – nazwa, plakietka
stanu, trzy duże liczby (wilgotność, temperatura gleby, bateria) i pasek wilgotności – a wersja tekstowa ma krótkie wiersze.
Elementy są kwadratowe, w pastelowych kolorach (czerwień – podlej, żółć – słaba bateria, zieleń – OK, szarość – brak
odczytów). Tytuł zaczyna się od tego, co ważne („Monstera – czas podlać”, „Poranny raport – do podlania: Monstera, Fikus
+1”), a w podglądzie na liście wiadomości widać wilgotność wszystkich roślin. Raport zaczyna się **zestawieniem kafelkami**
– po trzy w rzędzie, od najsuchszej gleby (do podlania na początku), z tymi samymi kodami co pulpit strony w chmurze (LWe, Zio): wilgotność, bateria, temperatura i
etykieta, gdy coś wymaga uwagi. Niżej każdy czujnik ma kartę z wykresem ostatnich
3 dób z samego HTML (kolumny po 4 godz.: niebieska kreska – średnia wilgotność, blady pasek – temperatura od najniższej do
najwyższej, różowe tło – poniżej progu podlania; przy wielu czujnikach wykres jest krótszy – 2 doby albo ostatnia doba – lub
ma szersze kolumny, żeby Gmail nie przyciął maila),
a wersja tekstowa linijkę `▁…█`. Pod czujnikami raport ma sekcję **„Urządzenia”**: kartę każdego telefonu (bateria,
ładowarka albo czas na baterii od odłączenia ładowarki, temperatura akumulatora) i Raspberry Pi (temperatura procesora),
obie z czasem od włączenia urządzenia i od startu programu, z ich ostatniej synchronizacji, z tymi samymi
ostrzeżeniami co panel WWW (mróz, upał, słaba bateria bez ładowarki, gorący procesor od 75 °C); urządzenie z ostrzeżeniem
albo milczące od 30 min liczy się do „Uwag” w tytule. Komputera z Windows tam nie ma – nie zgłasza baterii ani temperatury.
W stopce każdego maila jest wersja Glebosaurusa. Odbiorcy: `mail.alertRecipients` (alerty
i wiadomość próbna), `mail.reportRecipients` (raporty; puste = ci sami co alertów), `mail.adminRecipients` (log, „agent
milczy”). Wygląd obejrzysz bez wysyłania: `glebosaurus mail-preview` (w przeglądarce użyj widoku telefonu).

**Log techniczny dla administratora.** Agent trzyma dziennik w plikach dziennych `logs/glebosaurus-RRRRMMDD.log` obok pliku
konfiguracji i usuwa starsze niż `logs.retentionDays`. Wczorajszy dziennik każdy agent wysyła do chmury, a nadawca po 01:00
wysyła pod `mail.adminRecipients` osobny mail z dziennika każdego agenta: streszczenie (liczba wpisów, ostatnie ostrzeżenia i
błędy) i pełny dziennik jako załącznik `.log`. Dziennik nie zawiera kluczy czujników ani hasła Gmaila. Telefon albo
Raspberry Pi, który nie synchronizuje się z chmurą dłużej niż 30 min, daje mail „agent milczy”; komputer z Windows
(wyłączany na noc) nie – jego czujniki i tak przejmują inni agenci, a bez nich przychodzą alerty „brak odczytów”.

## Strona w chmurze

Strona właściciela na GitHub Pages (`https://wojciech-urbanowski.github.io/Glebosaurus/`, katalog [web/](web/)) czyta
chmurę wprost – bez komputera z agentem i spoza sieci domowej. Dziś:

- **Pulpit** – otwarte alerty, czujniki (od najsuchszej gleby) z ostatnim odczytem, agentem, który je czyta, i wykresem ostatnich 3 dób,
  odczyt na żądanie (pojedynczo i wszystkie – stan polecenia widać na karcie), raport na żądanie (prawdziwy mail – strona
  pyta, pokazując odbiorców), agenci z ostatnim sygnałem życia (bateria i temperatura telefonu, czas na baterii, procesor
  Pi, czas od włączenia i od startu programu), nadawca.
  Na telefonie (okno węższe niż 700 px) pulpit startuje w **widoku skróconym**: małe kafelki z trzyznakowym kodem
  czujnika (z nazwy: Laurowiśnia wejście → LWe, Zioła → Zio; pełna nazwa w dymku i na stronie czujnika), wilgotnością,
  baterią, temperaturą i etykietą ostrzeżenia, od najsuchszej gleby (do podlania na początku), agenci po jednym wierszu – bez wykresów, więc ładuje się tylko ostatni
  stan. Przełącznik **Skrócony / Pełny** przy tytule; wybór trwa do zamknięcia karty.
- **Strona czujnika** – stan teraz, przeglądalny wykres całej historii (3 doby … całość, przeciąganie, Ctrl + kółko, dwa
  palce, pasek przeglądu – jak w lokalnym panelu), otwarte alerty, ostatnie odczyty, kto czujnik czyta i słyszy (sygnał
  u każdego agenta), ustawienia z odnośnikiem do konfiguracji.
- **Alerty** – otwarte alerty: **potwierdzenie** (koniec przypomnień – alert zamknie się sam, gdy stan minie),
  **ręczne zamknięcie** (gdy stan trwa, nadawca otworzy nowy alert z mailem), **wyciszenie czujnika** do wybranej chwili;
  **urlop** – wyciszenie wszystkich alertów mailowych (raporty idą dalej, z notką o wyciszeniu); zamknięte alerty z 30 dni
  i **historia maili** (raporty, alerty, próbne – 90 dni) z podglądem treści w izolowanej ramce.
- **Konfiguracja** – odczyty i raporty (strefa, odstęp, pory, przypomnienia, retencja dzienników), poczta (konto Gmail,
  odbiorcy, hasło aplikacji i **próbny mail** przez obecnego nadawcę), czujniki (dodanie z pliku klucza z `pair`, progi,
  nowy klucz po resecie, archiwum zamiast usuwania – historia zostaje), agenci (nowy z kodem rejestracji i kodem QR dla
  telefonu, rola nadawcy i priorytet, wyłączenie, odcięcie) i strażnik healthchecks.io. Sekrety (hasło Gmaila, klucze
  czujników, adres strażnika) strona tylko zapisuje – nigdy ich nie pokazuje. Każdy zapis sprawdza, czy nikt nie zmienił
  konfiguracji w międzyczasie (np. w drugiej karcie), i wtedy prosi o odświeżenie zamiast nadpisać. Agenci przejmują
  zmiany sami przy najbliższej synchronizacji.
- **Parowanie zdalne** nowego czujnika przez agenta na Windows w jego zasięgu – wyżej, „Nowy czujnik: parowanie zdalne ze
  strony w chmurze”.

Konfiguracja chmury zmienia się tylko tutaj (plik konfiguracji chmury i `cloud config` usunięto 2026-11-21). Funkcje agenta
(próbny mail, wyciszenia i potwierdzenia alertów w mailach, archiwum maili, parowanie zdalne) działają od wersji 0.2.8 –
usługi na Windows i Raspberry Pi pobierają nowe wydanie same w ciągu doby; agent 0.2.7 ich nie wykonuje (strona je
pokazuje, ale maile idą jak dawniej).

Strona nie ma w kodzie adresu Twojego projektu (repozytorium jest publiczne) – dostaje go z odnośnika. Logowanie: e-mail,
hasło i kod TOTP z aplikacji uwierzytelniającej; dane dostaje tylko konto dodane jako właściciel. Włączenie (raz):

1. Migracje: `glebosaurus cloud migrate --admin cloud-admin.json --confirm`.
2. Panel Supabase → **Authentication**:
   - Sign In / Providers → wyłącz „Allow new users to sign up” (konta zakłada tylko właściciel);
   - Users → **Add user** → Create new user: Twój e-mail i mocne hasło, zaznacz „Auto Confirm User”;
   - URL Configuration → **Site URL**: adres strony (wypisze go `cloud web-link`).
3. Odnośnik: `glebosaurus cloud web-link --admin cloud-admin.json` – otwórz go w przeglądarce (albo zeskanuj kod QR
   telefonem; `--qr plik.png` zapisuje kod do pliku). Strona zapamięta projekt; odnośnik nie zawiera sekretów.
4. Pierwsze logowanie: hasło, potem strona pokaże kod QR do aplikacji uwierzytelniającej (Aegis, Google Authenticator,
   1Password…) i poprosi o kod z niej. Po tym powie, że konto nie jest jeszcze właścicielem – to oczekiwane.
5. Właściciel: `glebosaurus cloud owner --admin cloud-admin.json --email TWÓJ@ADRES --confirm` (wymaga dodanego TOTP –
   bez niego ktoś z samym hasłem mógłby dodać własny; lista – bez `--email`; odebranie dostępu – `--remove`). Odśwież stronę.
   Kolejne logowania – hasło i kod.

Sesja zostaje w przeglądarce do wylogowania („Wyloguj” – na cudzym komputerze zawsze). Strona na `github.io` dzieli
pamięć przeglądarki z innymi stronami GitHub Pages tego samego konta – nie publikuj tam stron z obcym kodem. Własna kopia
repozytorium (fork) publikuje stronę pod swoim adresem: Settings → Pages → Source „GitHub Actions”, workflow „Strona w
chmurze” (z każdym wydaniem albo ręcznie), a odnośnik – `cloud web-link --page https://<konto>.github.io/<repozytorium>/`.
Żeby strona szła też z tagu wydania: Settings → Environments → `github-pages` → Deployment branches and tags → reguła
typu Tag `v*` (domyślnie GitHub przyjmuje tylko `main`).

## Panel WWW (diagnostyka w przeglądarce)

Agent z sekcją `web` pokazuje w sieci lokalnej stan **wszystkich** czujników i agentów – trzyma lokalną kopię odczytów
wszystkich agentów (dociąga ją z chmury co 2 min). Wygląd jak w mailach: kwadratowe, pastelowe karty, jedna kolumna na
telefonie, a na szerokim ekranie kafle czujników i agentów wypełniają całą szerokość okna (tak samo strona w chmurze);
strony odświeżają się same.

- **Pulpit:** karta każdego czujnika (alerty, wilgotność, temperatura, bateria, wiek odczytu, który agent go czyta, problem
  z ostatnią próbą) z wykresem ostatnich 3 dób – od najsuchszej gleby, jak na stronie w chmurze; otwarte alerty, chmura i agenci (synchronizacja, bufor, nadawca), poczta,
  najbliższy raport, końcówka dziennika, ustawienia.
- **Stan telefonu i innych agentów:** w karcie każdego agenta wersja programu, a przy telefonie bateria, ładowarka,
  temperatura akumulatora i stan cieplny systemu, sieć i siła Wi-Fi – z jego ostatniej synchronizacji (telefon niczego
  nie wystawia, dokłada to do zwykłej wymiany z chmurą). Gorący albo zmarznięty telefon (akumulator od 45 °C albo
  poniżej 0 °C, przegrzewanie według systemu), baterię poniżej 30% bez ładowarki albo brak Wi-Fi panel pokazuje na górze
  strony (sama praca na baterii to nie problem).
- **Strona czujnika:** stan teraz z sygnałem (tu i u najlepiej słyszącego innego agenta), przeglądalny wykres całej
  historii (3 doby … rok, przesuwanie przeciąganiem, Ctrl + kółko, dwa palce), ostatnie odczyty, diagnostyka, ustawienia
  i wpisy dziennika o tym czujniku.
- **Odczyt na żądanie** („Odczytaj teraz”) idzie poleceniem przez chmurę do agenta, który czyta czujnik; wynik zwykle w
  ciągu 1–2 min. Ten sam czujnik najwyżej raz na minutę (bateria).
- **Raport na żądanie** („Wyślij raport teraz…”) wysyła **prawdziwy mail** przez obecnego nadawcę – panel najpierw pyta,
  pokazując odbiorców. Zaplanowane raporty idą dalej o swoich porach.

Konfiguracji panel nie zmienia – ta jest w chmurze. Włączenie:

1. Dodaj do pliku agenta sekcję `"web": { "port": 8470 }` (wzór w [examples/glebosaurus.config.json](examples/glebosaurus.config.json)).
2. Na urządzeniu agenta uruchom `glebosaurus web-password --config glebosaurus.config.json` i podaj hasło (co najmniej 12
   znaków, dwa razy). Polecenie zapisuje tylko **skrót** hasła w `glebosaurus-web.password`, tworzy certyfikat HTTPS
   `glebosaurus-web.pfx` i wypisuje adresy panelu oraz **odcisk SHA-256 certyfikatu**.
3. Uruchom agenta ponownie i otwórz np. `https://<nazwa-komputera>:8470/`. Przeglądarka ostrzeże, że certyfikat nie
   pochodzi z zaufanego urzędu – to oczekiwane (podpis własny); porównaj odcisk z tym z `web-password` i przejdź dalej.
4. Windows: dostęp z innych urządzeń wymaga zgody Zapory (przy pierwszym starcie usługi Windows pyta – zezwól w sieci
   prywatnej) albo reguły (PowerShell jako administrator; `web-password` wypisuje ją z właściwym portem):

```powershell
New-NetFirewallRule -DisplayName "Glebosaurus panel" -Direction Inbound -Protocol TCP -LocalPort 8470 -Profile Private -RemoteAddress LocalSubnet -Action Allow
```

Zabezpieczenia: połączenia spoza loopbacku i sieci prywatnych są odrzucane (węższą listę ustawia `web.allowedNetworks`);
HTTPS z certyfikatem z podpisem własnym (ECDSA P-256, odnawiany automatycznie); na dysku tylko skrót hasła (PBKDF2-SHA256),
ciasteczko sesji `Secure`, `HttpOnly`, `SameSite=Strict`, blokada adresu po 5 błędnych hasłach w 15 min; panel nie pokazuje
kluczy czujników ani hasła Gmaila; ścisłe nagłówki (CSP bez skryptów inline), akcje tylko z samego panelu. Kłopot z panelem
kończy się wpisem w dzienniku – agent pracuje dalej. Pliki `glebosaurus-web.password` i `glebosaurus-web.pfx` są sekretami.

## Kopia zapasowa chmury

Darmowy plan Supabase kopii nie robi, więc robi ją Glebosaurus:

```powershell
glebosaurus cloud backup --admin cloud-admin.json            # teraz; domyślnie do backups/ obok pliku administratora, 14 najnowszych
```

Kopia to jeden plik ZIP z jednej chwili (transakcja tylko do odczytu): wszystkie tabele jako CSV (bez dzienników agentów),
lista migracji i **odszyfrowane** sekrety z Vault (klucze Tuya, hasło Gmaila, adres healthchecks.io) – w zrzucie bazy są
zaszyfrowane kluczem projektu, który przepada razem z projektem. Plik jest więc sekretem jak plik administratora; poza
komputer – tylko w zaszyfrowane miejsce. Codziennie robi go agent z sekcją `cloud.backup` w pliku agenta (raz na dzień, przy
pierwszej okazji): potrzebuje pliku administratora z adresem projektu i hasłem bazy – bez klucza tajnego – więc tylko jeden
zaufany agent, najlepiej ten, który pracuje stale. Odtwarzania z kopii jeszcze nie ma (ROADMAP, faza 4).

## Android: agent zbierający

Telefon (Android 10+; sprawdzone na Xiaomi 11 Lite 5G NE z Androidem 14 i HyperOS) na Wi-Fi zbiera
odczyty jak każdy agent, ale nie wysyła maili. Przydaje się tam, gdzie komputer nie słyszy czujników. Projekt:
[ARCHITEKTURA](docs/ARCHITEKTURA.md), zasada 12.

1. **Agent w chmurze i kod QR** – właściciel na komputerze (plik administratora musi mieć `publishableKey`):

   ```powershell
   glebosaurus cloud agent --admin cloud-admin.json --name telefon --confirm --qr telefon-qr.png
   ```

   Kod QR zawiera adres projektu, klucz publikowalny i jednorazowy kod rejestracji (24 h) – po rejestracji usuń plik. Bez
   `--qr` kod QR jest w konsoli.
2. **Instalacja:** `Glebosaurus-<wersja>-android.apk` z wydania na GitHubie (albo `./deploy/build-android.ps1 -Install`).
   Android zapyta o zgodę na instalację z tego źródła. Aktualizacja = nowszy APK zainstalowany na starym (dane i
   rejestracja zostają); APK podpisany innym kluczem trzeba najpierw odinstalować.
3. **Rejestracja:** w aplikacji „Zeskanuj kod QR” (skaner z Usług Google Play) albo „Wklej kod”, jeśli inny skaner pokazał
   tekst `glebosaurus://enroll?…`. Agent rusza sam, gdy są uprawnienia.
4. **Ustawienia telefonu** (sekcja „Przygotowanie telefonu” na ekranie pokazuje, czego brakuje):
   - uprawnienia: „Urządzenia w pobliżu” (Android 12+; na 10–11 – lokalizacja) i powiadomienia;
   - „Bateria” → bez optymalizacji baterii;
   - MIUI/HyperOS: „Autostart” → włącz Glebosaurusa; Oszczędzanie baterii → **Bez ograniczeń**; w ostatnich aplikacjach
     przytrzymaj Glebosaurusa i zablokuj (kłódka);
   - jeśli telefon wisi na ładowarce bez przerwy, a system ma ochronę akumulatora (ładowanie do 80%) – włącz ją;
   - nie instaluj na tym telefonie Smart Life (walczyłaby o połączenia z czujnikami);
   - **blokada ekranu:** po restarcie telefonu agent rusza dopiero po pierwszym odblokowaniu (wcześniej Android nie
     udostępnia aplikacji jej danych); bez odblokowania po 30 min przyjdzie mail „agent milczy”.
5. **Miejsce na telefon:** „Zasięg czujników” – podgląd na żywo (3 min) mocy sygnału każdego czujnika.

Ekran pokazuje to samo co panel WWW (który agent czyta który czujnik, ostatnie odczyty wszystkich agentów, synchronizacja,
alerty, agenci), stan telefonu (bateria, ładowarka, temperatura akumulatora i stan cieplny systemu, sieć i siła Wi-Fi –
idą też w sygnale życia do chmury, więc widać je w panelu WWW komputera) i ostatnie wpisy dziennika. Agent pracuje jako usługa ze stałym powiadomieniem; „Zatrzymaj agenta” kończy bieżący odczyt i
oddaje czujniki innym. Token i kopia konfiguracji z kluczami Tuya są zaszyfrowane kluczem z Android Keystore (odinstalowanie
aplikacji je kasuje – potem nowa rejestracja). Dziennik: `adb logcat -s Glebosaurus`.

## Raspberry Pi: nadawca maili

Raspberry Pi pracuje bez przerwy, więc dobrze nadaje się na **głównego nadawcę maili** (priorytet 1; komputer z Windows
zostaje zapasowym – przejmie wysyłkę ok. 7 min po zniknięciu Pi). Na razie Pi pracuje **bez Bluetooth** (`"bluetooth":
false`) i nie musi stać przy czujnikach: synchronizuje się z chmurą, liczy alerty z odczytów innych agentów, wysyła maile,
sygnał healthchecks.io i swój dziennik; czytanie czujników na Pi to kolejny etap (ROADMAP 2.3b). Wymagania: 64-bitowy
Raspberry Pi OS (albo inny Debian/Ubuntu arm64 z systemd – `uname -m` pokazuje `aarch64`), dostęp do internetu.
**Na prawdziwym Pi jeszcze niesprawdzone** – skrypt instalacji sprawdza CI (Ubuntu arm64 z systemd).

1. **.NET** – paczka jest zależna od frameworka, więc najpierw ASP.NET Core Runtime 11 (sam .NET Runtime nie wystarczy).
   Do `/opt/dotnet`, nie do katalogu domowego (usługa go nie widzi):

   ```bash
   curl -fsSLO https://dot.net/v1/dotnet-install.sh
   sudo bash dotnet-install.sh --channel 11.0 --runtime aspnetcore --install-dir /opt/dotnet
   sudo ln -sf /opt/dotnet/dotnet /usr/local/bin/dotnet
   ```

   Runtime aktualizujesz sam (samoaktualizacja Glebosaurusa tego nie robi): co jakiś czas te same dwa pierwsze polecenia,
   potem `sudo systemctl restart glebosaurus`. Wydanie na nowszym .NET skrypt zainstaluje dopiero po doinstalowaniu
   runtime'u – do tego czasu agent pracuje w dotychczasowej wersji, a dziennik aktualizacji mówi, co zrobić.

2. **Instalacja** – skrypt z wydania (ten sam później aktualizuje):

   ```bash
   curl -fsSLO https://github.com/wojciech-urbanowski/Glebosaurus/releases/latest/download/install-linux.sh
   sudo bash install-linux.sh
   ```

   Tworzy użytkownika systemowego `glebosaurus` (bez logowania), program w `/opt/glebosaurus/app` (właściciel root), dane
   w `/opt/glebosaurus/data` (konfiguracja, token, baza, dzienniki – tylko dla `glebosaurus`), usługę
   `glebosaurus.service` (start przy uruchomieniu systemu, podnoszona po awarii), timer aktualizacji i polecenie
   `glebosaurus`, które uruchamia agenta jako `glebosaurus` w katalogu danych. Bez konfiguracji usługa nie startuje.

3. **Konfiguracja** – z wzoru, który skrypt zostawił w `data/`:

   ```bash
   sudo cp /opt/glebosaurus/data/glebosaurus.config.example.json /opt/glebosaurus/data/glebosaurus.config.json
   sudo nano /opt/glebosaurus/data/glebosaurus.config.json
   ```

   Wpisz `cloud.url` i `cloud.publishableKey` (jak na innych agentach) i dopisz `"bluetooth": false`.

4. **Rejestracja** – na komputerze właściciela agent z priorytetem 1 (dotychczasowy nadawca zostaje z 2), na Pi kod:

   ```powershell
   glebosaurus cloud agent --admin cloud-admin.json --name malina --sender-priority 1 --confirm
   ```

   ```bash
   sudo glebosaurus enroll                 # pyta o kod, nie pokazując go
   sudo systemctl start glebosaurus
   journalctl -u glebosaurus -f            # dziennik na żywo; pliki dzienne: /opt/glebosaurus/data/logs
   ```

   Po kilku minutach Pi przejmuje blokadę nadawcy (dotychczasowy nadawca oddaje ją ważniejszemu, gdy ten jest obecny
   od 2 min, w bezpiecznej chwili) – widać to w panelu WWW i na ekranie telefonu („nadawca: malina”). W dzienniku Pi
   pojawia się „Bluetooth wyłączony w konfiguracji”; ostrzeżenie, że agent nie ma roli nadawcy, znaczy, że zabrakło
   `--sender-priority`.

5. **Opcjonalnie:** panel WWW (sekcja `web` w pliku agenta, potem `sudo glebosaurus web-password` i `sudo systemctl
   restart glebosaurus`; adres `https://<nazwa-pi>:8470/`) i **codzienna kopia chmury** – tylko na jednym agencie (na Pi,
   bo pracuje stale; z dotychczasowego agenta usuń wtedy `cloud.backup`). Plik administratora z adresem projektu i hasłem
   bazy (bez klucza tajnego) kopiuj tak, żeby należał do usługi:

   ```bash
   sudo install -o glebosaurus -g glebosaurus -m 600 cloud-admin.json /opt/glebosaurus/data/
   ```

   i dopisz w sekcji `cloud`: `"backup": { "adminFile": "cloud-admin.json" }` (kopie w `data/backups`).

**Aktualizacje** przychodzą same: timer 5 min po starcie systemu i codziennie o 03:30 sprawdza wydania na GitHubie.
Nowszą wersję instaluje skrypt z tego wydania (sprawdzony skrótem SHA-256): pobiera i sprawdza paczkę, próbuje uruchomić
nowy program, dopiero potem czysto zatrzymuje agenta (kończy bieżącą wysyłkę) i podmienia program (poprzedni zostaje w
`app.old`). Gdy nowa wersja nie przepracuje 45 s bez restartu, wraca poprzednia, a nieudana wersja czeka dobę. Dziennik:
`journalctl -u glebosaurus-update` i `/opt/glebosaurus/updates/install-last.log`.

```bash
sudo bash /opt/glebosaurus/install-linux.sh                           # aktualizacja teraz (albo naprawa: usługa, timer, prawa)
sudo bash /opt/glebosaurus/install-linux.sh --version 0.2.3           # konkretna (także starsza) wersja
sudo bash /opt/glebosaurus/install-linux.sh --auto-updates off        # bez samoaktualizacji (on – z powrotem)
sudo bash /opt/glebosaurus/install-linux.sh --uninstall [--remove-data]   # dane zostają, chyba że --remove-data
sudo systemctl stop glebosaurus                                       # czyste zatrzymanie (start: systemctl start)
```

Polecenia agenta na Pi uruchamiaj przez `sudo glebosaurus …` (np. `enroll`, `web-password`, `mail-preview --out
podglad`) – działają jako `glebosaurus` w katalogu danych, więc ścieżki względne liczą się od `/opt/glebosaurus/data`.
Drugi `run` obok usługi kończy się kodem 4. Narzędzia właściciela (`cloud …`) uruchamiaj na swoim komputerze, nie na Pi.

## Budowanie i testy

```powershell
dotnet build Glebosaurus.slnx -c Release
dotnet test --solution Glebosaurus.slnx -c Release
```

`global.json` włącza Microsoft Testing Platform (wymagane przez xunit.v3 na SDK 10+). Testy schematu i funkcji SQL działają
na **próbnym** projekcie Supabase (plik administratora w `local/cloud-admin.test.json`) i tylko na żądanie – każdy przebieg
czyści próbną bazę i stosuje migracje od zera; bez zmiennej są pomijane. Funkcje strony w chmurze idą też przez prawdziwe
Supabase Auth i Data API: przebieg zakłada w Auth próbnego projektu konto testowe z TOTP i usuwa je na końcu – do tego
plik próbnego projektu potrzebuje `publishableKey` i `secretKey` (bez nich te testy są pomijane):

```powershell
$env:GLEBOSAURUS_CLOUD_TESTS = '1'; dotnet test --project tests/Glebosaurus.Cloud.Tests -c Release
```

| Projekt | Rola |
|---|---|
| `Glebosaurus.Tuya` | protokół Tuya BLE 3.x, lokalne przypisanie, sesja, profil czujnika |
| `Glebosaurus.Core` | konfiguracja, alerty, harmonogram raportów, szablony maili, wykresy, części agenta (synchronizacja, zbieracz, nadawca, panel) |
| `Glebosaurus.Data` | lokalna baza SQLite (bufor odczytów, kopia odczytów innych agentów) |
| `Glebosaurus.Mail` | wysyłka przez Gmail (MailKit, hasło aplikacji) |
| `Glebosaurus.Web` | panel diagnostyczny WWW wbudowany w `run` (Kestrel, HTTPS, hasło) |
| `Glebosaurus.Cloud` | klient chmury dla agentów: funkcje SQL Supabase przez Data API, ochrona tokenu i kopii konfiguracji, healthchecks.io |
| `Glebosaurus.Cloud.Admin` | narzędzia właściciela: połączenie z bazą, migracje z `supabase/migrations/`, zapis konfiguracji, agenci, kopia zapasowa |
| `Glebosaurus.Agent` | CLI i agent na Windows/Linux (Shiny.BluetoothLE) |
| `Glebosaurus.Service` | usługa Windows bez okna (`glebosaurus-service.exe`): uruchamia i pilnuje agenta, sprawdza wydania |
| `Glebosaurus.Android` | agent na Androida – poza `Glebosaurus.slnx` (wymaga obciążenia `android`) |

Pliki wydania dla Windows (paczka samodzielna, skrypt instalacji, `SHA256SUMS`) buduje `./deploy/package-windows.ps1`, a
dla Linuksa (paczka linux-arm64 zależna od frameworka i `install-linux.sh`, wiersze dopisane do tego samego `SHA256SUMS`)
`./deploy/package-linux.ps1` (PowerShell 7; wynik w `publish/release`). Wydanie: wersja w `Directory.Build.props`, potem
tag `v<wersja>` – workflow [release.yml](.github/workflows/release.yml) uruchamia testy, buduje paczki i APK, próbuje
zainstalować paczki skryptami (Windows i Linux arm64) i publikuje wydanie; zainstalowane usługi znajdą je same w ciągu doby.
[ci.yml](.github/workflows/ci.yml) buduje i testuje każdy push do `main` i każdy PR (także APK), a na `ubuntu-24.04-arm`
sprawdza `install-linux.sh` z systemd (`deploy/test-install-linux.sh`: instalacja, samoaktualizacja z udawanego wydania,
zepsute wydanie, usługa, odinstalowanie). Ten sam skrypt próbny działa też w Git Bash na Windows – z paczkami
`package-linux.ps1 -Runtime linux-x64`, bez części z systemd.

Agent Android potrzebuje obciążenia `android` (`dotnet workload install android`), JDK 17+ i Android SDK. Buduje go skrypt
(APK w `publish/android`, podpisany kluczem wydań z `local/`, jeśli jest; `-Install` instaluje na podłączonym telefonie
przez `adb`):

```powershell
./deploy/build-android.ps1 -Toolchain D:\narzedzia\android-toolchain -Install   # katalog z dotnet, jdk i android-sdk (bez administratora)
./deploy/build-android.ps1 -CreateKeystore                                    # jednorazowo: klucz wydań w local/
```

## Licencja

Glebosaurus to wolne oprogramowanie na licencji **GNU Affero General Public License w wersji 3 lub późniejszej**
(AGPL-3.0-or-later, pełny tekst: [LICENSE](LICENSE)). Wolno go używać – także zarobkowo – zmieniać i rozpowszechniać, ale
każda zmieniona wersja musi być dostępna z pełnym kodem źródłowym na tej samej licencji, również wtedy, gdy udostępnia się
ją innym tylko przez sieć (np. panel WWW albo usługa zbudowana na Glebosaurusie). Program jest dostarczany bez żadnej
gwarancji. Nota prawna i dodatkowe zezwolenie dla APK (biblioteka Google Play services): [NOTICE.md](NOTICE.md).

Kod protokołu Tuya powstał na podstawie projektów MIT – [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Kod wysyłki Gmail
pochodzi z LibrusNotifier (ten sam autor).
