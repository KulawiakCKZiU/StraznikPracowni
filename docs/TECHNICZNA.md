# Strażnik Pracowni – dokumentacja techniczna

Opis dla administratorów i programistów: architektura, protokół, bezpieczeństwo, moduły natywne i budowanie
ze źródeł. Opis dla użytkownika jest w [przewodniku](PRZEWODNIK.md).

## Spis treści

1. [Architektura](#1-architektura)
2. [Tryby uruchomienia](#2-tryby-uruchomienia)
3. [Sieć i protokół](#3-sieć-i-protokół)
4. [Bezpieczeństwo](#4-bezpieczeństwo)
5. [Polecenia agenta](#5-polecenia-agenta)
6. [Obraz: podgląd, sterowanie, prezentacja](#6-obraz-podgląd-sterowanie-prezentacja)
7. [Zdalne logowanie – Credential Provider](#7-zdalne-logowanie--credential-provider)
8. [Blokady i ustawienia systemu](#8-blokady-i-ustawienia-systemu)
9. [Pilot w telefonie](#9-pilot-w-telefonie)
10. [Pliki, rejestr, dzienniki](#10-pliki-rejestr-dzienniki)
11. [Budowanie ze źródeł](#11-budowanie-ze-źródeł)
12. [Struktura repozytorium](#12-struktura-repozytorium)
13. [Ograniczenia i znane zachowania](#13-ograniczenia-i-znane-zachowania)

---

## 1. Architektura

```
┌──────────────────────────── komputer nauczyciela ────────────────────────────┐
│  StraznikPracowni.exe (WPF, uprawnienia administratora)                       │
│   • konsola pracowni (LabPage, okna zdalne)   • zakładki „Ten komputer”       │
│   • StraznikScreen.exe capture/view/wall      • pilot: hotspot + HTTP :47814  │
└───────────────┬───────────────────────────────────────────────────────────────┘
                │  UDP 47811 – wyszukiwanie (broadcast)
                │  TCP 47810 – TLS 1.2, wzajemne certyfikaty, JSON / strumień binarny
                │  HTTP 47812 – instalator agenta (tylko na czas udostępniania)
┌───────────────▼──────────────── komputer ucznia (×N) ────────────────────────┐
│  usługa „StraznikPracowniAgent” (LocalSystem)                                 │
│   C:\Program Files\StraznikPracowni\StraznikPracowni.exe /service             │
│   • polecenia (AgentCommands, ManageCommands, FileCommands, …)                │
│   • pomocnicy w sesji ucznia: StraznikScreen.exe capture/display/snap,        │
│     /logon-input, okno „Oddaj pracę”, procesy PowerShell na koncie ucznia     │
│   • StraznikCP.dll – Credential Provider (zdalne logowanie)                   │
└───────────────────────────────────────────────────────────────────────────────┘
```

- **Jeden plik wykonywalny** (.NET Framework 4.8, x64) pełni rolę konsoli i agenta. Moduły natywne
  (`StraznikScreen.exe`, `StraznikCP.dll`), skrypty i ikony są w nim jako **zasoby osadzone**.
  Agent wypakowuje je przy starcie do `C:\Program Files\StraznikPracowni`.
- **Bez serwera, domeny i chmury.** Konsola sama znajduje agentów w sieci lokalnej i łączy się z nimi bezpośrednio.
- **Agent działa jako LocalSystem**, bo blokady wymagają zapisu w HKLM i w gałęziach HKU wszystkich kont.
  Rzeczy, które muszą działać w sesji ucznia (obraz, okna, odświeżenie pulpitu), uruchamia jako procesy pomocnicze
  w sesji konsoli (`WTSQueryUserToken` / `CreateProcessAsUser`), na koncie SYSTEM albo ucznia.
- **Stan docelowy sali.** Polecenia dla wyłączonych komputerów czekają w kolejce w `pracownia.json`
  i wykonują się po pojawieniu się agenta. Konsola wykrywa starszą kompilację agenta (znacznik build
  w `InformationalVersion`) i sama go aktualizuje (`agent.update` → `aktualizacja.exe /apply-update`).

## 2. Tryby uruchomienia

| Polecenie | Działanie |
|---|---|
| `StraznikPracowni.exe` | Konsola (WPF). Gdy plik ma dopisany klucz konsoli, otwiera okno instalacji agenta. |
| `/install [/quiet]` | Instaluje albo aktualizuje agenta: kopia do Program Files, usługa, reguły zapory, zaufany klucz konsoli. |
| `/uninstall [/quiet]` | Usuwa usługę, reguły zapory, klucze i pliki oraz **zdejmuje wszystkie blokady**. |
| `/service` | Proces usługi agenta (uruchamiany przez SCM). |
| `/apply-update` | Podmiana pliku agenta podczas aktualizacji z konsoli. |
| `/logon-input` | Pomocnik logowania na pulpicie `Winlogon` (zapas dla Credential Providera). |

## 3. Sieć i protokół

| Port | Protokół | Kierunek | Zastosowanie |
|---|---|---|---|
| 47810 | TCP + TLS 1.2 | konsola → agent | polecenia, strumienie obrazu, przesyłanie plików |
| 47811 | UDP | konsola → broadcast | wyszukiwanie agentów |
| 47812 | HTTP | uczeń → konsola | strona i plik instalatora agenta (tylko gdy włączone udostępnianie) |
| 47814 | HTTP | telefon → konsola | pilot prezentacji (tylko w sieci hotspotu) |
| 9, 7 | UDP | konsola → broadcast | Wake-on-LAN (magiczny pakiet) |

Reguły zapory agenta wpuszczają ruch **tylko z podsieci lokalnej** (`remoteip=localsubnet`) i tylko do programu agenta.

**Wyszukiwanie:** konsola wysyła ustalony ciąg (magic) na adresy broadcast wszystkich kart. Agent odpowiada nazwą
komputera i podstawowymi danymi. Komputery są rozpoznawane **po nazwie**, nie po IP, bo DHCP może zmieniać adresy.

**Wiadomości:** `[4 bajty długości, big-endian][JSON w UTF-8]`. Każde polecenie to słownik z polem `op`,
a odpowiedź zawiera `ok`, `data` albo `error`. Polecenia strumieniowe (`screen.stream`, `screen.show`) po wymianie
JSON przełączają połączenie w tryb binarny: `[u32 długość][typ][dane]`, czyli klatki H.264, PING/PONG,
prośby o klatkę kluczową i zdarzenia wejścia.

## 4. Bezpieczeństwo

**Parowanie kluczem, bez haseł:**

1. Przy pierwszym uruchomieniu konsola tworzy certyfikat RSA 2048 z własnym podpisem. Klucz prywatny jest
   zaszyfrowany **DPAPI** na koncie nauczyciela (`%APPDATA%\StraznikPracowni\konsola.key`).
2. Instalator agenta zawiera **publiczny** certyfikat konsoli. W wariancie „link” jest on dopisany na końcu pliku exe
   (`[DER][długość][znacznik]`, `AgentPackage`), a w wariancie „pendrive” leży obok jako `nauczyciel.cer`.
3. Agent zapisuje odcisk SHA-256 certyfikatu konsoli w `HKLM\SOFTWARE\StraznikPracowni\Agent` (`ZaufaneKonsole`,
   może być kilka) i tworzy własny certyfikat w magazynie `LocalMachine\My`.
4. Każde połączenie to **TLS 1.2 z wzajemnym uwierzytelnieniem**. Agent odrzuca konsolę spoza listy zaufanych
   i niczego nie wykonuje. Konsola zapamiętuje klucz każdego agenta (TOFU), a jego zmianę pokazuje jako
   stan *Zmieniony klucz*.

**Zasady przyjęte w projekcie:**

- **Hasła logowania nigdy nie są zapisywane** ani logowane. Trafiają jednorazowo przez TLS do agenta, a dalej przez
  nazwany potok dostępny tylko dla SYSTEM (`\\.\pipe\StraznikPracowniLogon`) do Credential Providera.
- Agent nie pozwala usunąć ani przemianować katalogu głównego dysku, `Windows`, `Program Files` ani `C:\Users`.
- Program **nie obchodzi zabezpieczeń Windows**, takich jak Smart App Control, Defender czy UCPD. Tam, gdzie Windows
  blokuje bezpośredni zapis (np. widżety pod UCPD), używa oficjalnej drogi, czyli lokalnych zasad grupy.
- Strona pilota odpowiada tylko na adresie hotspotu i tylko z losowym kluczem (24 znaki, porównanie
  w stałym czasie). Ustawienia pilota są zaszyfrowane DPAPI.

## 5. Polecenia agenta

| Grupa | Polecenia (`op`) |
|---|---|
| Stan | `status` (nazwa, użytkownik, CPU/RAM, czas pracy, MAC, blokady, wersja) |
| WWW | `web.block`, `web.unblock`, `web.open`, `net.block`, `net.unblock` (cały internet) |
| USB | `usb.block`, `usb.unblock` |
| Ekran | `screen.snap`, `screen.stream` (`mode`: pełny, `thumb`, `snaps`), `screen.show`, `screen.lock`, `screen.unlock` |
| Personalizacja | `personalize.get`, `personalize.screen`, `personalize.theme`, `personalize.taskbar`, `wallpaper` |
| Zasilanie | `power.shutdown`, `power.restart`, `power.logoff`, `power.cancel`, `power.wolprep` |
| Sesja | `session.accounts`, `session.logon` |
| Pliki | `fs.places`, `fs.list`, `fs.read`, `fs.write`, `fs.mkdir`, `fs.rename`, `fs.delete` (fragmenty po 4 MB) |
| Zbieranie prac | `collect.start`, `collect.status`, `collect.done` |
| Konta | `accounts.list`, `accounts.create`, `accounts.update`, `accounts.delete`, `accounts.unlock` |
| Programy | `programs.list` (+ ikony PNG), `programs.startup`, `programs.block`, `programs.unblock`, `programs.install`, `programs.installMachine` |
| Czyszczenie | `cleanup.run` |
| Agent | `agent.update`, `agent.uninstall` |

Strony „Zarządzaj” (konta, programy, pobieranie, czyszczenie) to te same kontrolki WPF co lokalnie.
Dostają obiekt `RemoteScope`: `null` oznacza ten komputer, a lista stanowisk oznacza zdalnie. Dane przechodzą jako
DTO (publiczne pola ↔ JSON).

## 6. Obraz: podgląd, sterowanie, prezentacja

Natywny pomocnik **`StraznikScreen.exe`** (C++17, x64, bez zależności poza systemem):

| Tryb | Strona | Technika |
|---|---|---|
| `capture` | uczeń | DXGI Desktop Duplication → konwersja BGRA→NV12 na GPU → H.264 Media Foundation (domyślnie koder programowy ~3–5 ms/klatkę, 60 kl./s) |
| `capture thumb` | uczeń | zmniejszanie mipmapami na GPU do 480×270, ≤10 kl./s, ~0,4 Mb/s, ~1–2% CPU |
| `snap` / `snap loop` | uczeń | JPEG (WIC) tylko po zmianie obrazu, najwyżej 1/s – miniatury na kafelkach |
| `capture monitor X Y` | nauczyciel | prezentacja wybranego monitora (piksele fizyczne, także monitor na drugiej karcie) |
| `capture window HWND` | nauczyciel | Windows.Graphics.Capture (C++/WinRT); procesor wideo skaluje do stałego 1920×1080 z zachowaniem proporcji |
| `view` | nauczyciel | dekoder H.264 MF + procesor wideo D3D11 (NV12→RGB i skalowanie na karcie); zrzut (PNG, WIC) i nagranie (MP4, `IMFSinkWriter`, H.264, 30 kl./s) okna razem z paskiem tytułu przez Windows.Graphics.Capture – pasek przycisków jest osobnym oknem z `WDA_EXCLUDEFROMCAPTURE` |
| `wall` | nauczyciel | „Podgląd pracowni”: dekoder na kafelek, jeden procesor wideo, napisy Direct2D |
| `display` | uczeń | 1 = blokada (czarny ekran + kłódka), 2 = prezentacja na pełnym ekranie; dekodowanie sprzętowe DXVA, wyświetlana tylko najnowsza klatka |

- **Sterowanie:** okno podglądu wysyła 12-bajtowe pakiety wejścia: rodzaj, flagi, x/y 0..65535, kółko, scan/vk.
  Klawiaturę przechwytuje hak `WH_KEYBOARD_LL`, więc Win i Alt+Tab trafiają do ucznia. U ucznia pomocnik wykonuje
  `SendInput` na aktywnym pulpicie i sam przełącza się na pulpit `Winlogon` (ekran logowania, UAC).
  Po rozłączeniu puszcza wciśnięte klawisze.
- **Prezentacja:** konsola uruchamia jeden lokalny `capture` i rozsyła ten sam strumień do wszystkich stanowisk
  (`ScreenBroadcast`). Każde stanowisko ma kolejkę do 20 klatek. Gdy nie nadąża, zaległości są wyrzucane, a konsola
  prosi o klatkę kluczową (prośby zbierane najwyżej co 400 ms). Agent ma kolejkę 8 klatek i małe bufory TCP
  (odbiór 256 KB, nadawanie 128 KB), żeby opóźnienie nie rosło w buforach systemowych.
- **Blokada wejścia u ucznia:** haki LL myszy i klawiatury odrzucają zdarzenia fizyczne i przepuszczają wstrzyknięte,
  więc sterowanie z konsoli nadal działa. Okna co 1 s wracają na wierzch, a strażnik co 2 s ponownie uruchamia pomocnika,
  np. po wylogowaniu.
- Pasek „Prezentujesz…” ma `WDA_EXCLUDEFROMCAPTURE`, więc nie trafia do strumienia.

## 7. Zdalne logowanie – Credential Provider

`StraznikCP.dll` (C++/COM, `ICredentialProvider`) jest rejestrowana przez agenta przy starcie
(`{408FC9E9-281B-40A3-B097-F5927981BA91}`) i usuwana przy odinstalowaniu.

1. Konsola wysyła `session.logon` z kontem i hasłem. Agent najpierw sprawdza hasło (`LogonUser`)
   i dopiero potem wylogowuje bieżącego ucznia.
2. Agent przekazuje dane potokiem dostępnym tylko dla SYSTEM. Dostawca, który bez zlecenia nie pokazuje żadnego
   kafelka, zgłasza autologowanie i oddaje dane do LogonUI.
3. Obsługiwane są `CPUS_LOGON` i `CPUS_UNLOCK_WORKSTATION`, czyli odblokowanie ekranu blokady tego samego konta.
4. Zapas: pomocnik `/logon-input` na pulpicie `Winlogon` wybiera kafelek konta przez UI Automation i wpisuje hasło
   przez `SendInput`.

## 8. Blokady i ustawienia systemu

| Funkcja | Mechanizm |
|---|---|
| Blokada stron | Zasady przeglądarek w HKLM: Chrome, Edge, Opera (`URLBlocklist=*` + `URLAllowlist`), Firefox (`WebsiteFilter`). Opcjonalne zamknięcie procesów przeglądarek. |
| Blokada internetu | Reguła Zapory Windows „Straznik Pracowni - blokada internetu”: ruch wychodzący, akcja *block*, wszystkie profile, adresy zdalne = wszystko poza 10/8, 172.16/12, 192.168/16, 127/8, 169.254/16, 224/3 (IPv4) oraz fc00::/7, fe80::/10, ff00::/8 (IPv6). Wyłączona zapora jest włączana (z ostrzeżeniem). Stan odczytywany z `FirewallPolicy\FirewallRules`. |
| Blokada USB | Zasada `HKLM\SOFTWARE\Policies\Microsoft\Windows\RemovableStorageDevices\Deny_All=1` („Wszystkie klasy magazynów wymiennych: odmów dostępu”) – pamięci USB, WPD (telefony), CD/DVD; urządzenia wejścia (HID) bez zmian. |
| Tapeta | Zasady `Policies\System\Wallpaper` (wymuszenie) i `Policies\ActiveDesktop\NoChangingWallPaper` (blokada zmiany); odświeżenie pulpitu procesem na koncie ucznia. |
| Ekran i uśpienie | Aktywny plan zasilania (`PowerWriteACValueIndex` / `PowerSetActiveScheme`), wygaszacz w HKU każdego konta, zasady blokujące zmianę. |
| Motyw, pasek zadań | Wartości w HKU każdego konta + zasady komputera; `WM_SETTINGCHANGE` (ImmersiveColorSet, TraySettings). Widżety przez lokalne zasady grupy (`IGroupPolicyObject`, `Registry.pol`, `RefreshPolicyEx`), bo UCPD blokuje bezpośredni zapis. |
| Blokada programu | Folder instalacji programu dostaje ACL bez dziedziczenia: dostęp mają tylko SYSTEM, Administratorzy i TrustedInstaller. Oryginalny SDDL jest zapamiętany w rejestrze i przywracany przy odblokowaniu. |
| Autostart | `Run` (HKLM, HKU ucznia), folder Autostart, `StartupApproved`. |
| Wake-on-LAN | Agent ok. 45 s po starcie i przed wyłączeniem ustawia `HiberbootEnabled=0` i „Wake on Magic Packet” na fizycznych kartach. Konsola zapamiętuje MAC z raportu agenta. |
| Wyłączanie | `InitiateShutdown` z `SHUTDOWN_INSTALL_UPDATES`, zapas `shutdown.exe`. |
| Instalacja programu | `programs.install`: `latest.yml` z wydania GitHub (electron-builder) → pobranie do `%ProgramData%\StraznikPracowni\Instalatory` (zapis tylko SYSTEM i administratorzy) → weryfikacja SHA-512 → `/S` na koncie ucznia; jedna automatyczna ponowna próba. |
| Instalacja dla wszystkich kont | `programs.installMachine` (tylko programy z listy agenta: `winrar`, `7zip`). **WinRAR:** numer najnowszej polskiej wersji ze strony rarlab.com → pobranie `winrar-x64-NNNpl.exe` → weryfikacja podpisu Authenticode (`WinVerifyTrust` + wydawca „win.rar GmbH”) → `/S` na koncie SYSTEM. Ta sama wersja już zainstalowana (rejestr `Uninstall\WinRAR archiver`) – bez zmian. **7-Zip:** najnowsze wydanie z API GitHuba (`ip7z/7zip`, oficjalne repozytorium autora) → pobranie `7zNNNN-x64.exe` → zgodność SHA-256 z polem `digest` zasobu → `/S` na koncie SYSTEM; ta sama wersja w `Uninstall\7-Zip` – bez zmian. |

Wszystkie blokady Strażnika są zdejmowane przy odinstalowaniu (`AgentInstaller.RemoveAllLocks`).

## 9. Pilot w telefonie

- **Hotspot:** WinRT `NetworkOperatorTetheringManager` wywoływany z osadzonego skryptu PowerShell. Sieć
  „Straznik-Pilot” ma losowe hasło (12 znaków). Watchdog co 30 s włącza hotspot ponownie, bo Windows wyłącza go
  po kilku minutach bez klientów.
- **Serwer:** `HttpListener` na `http://+:47814/`. Przyjmuje tylko żądania, których adres lokalny to adres hotspotu
  (192.168.137.x; adresy 169.254.x.x są pomijane), i tylko z ważnym kluczem `?k=`.
- **API:** `/` (strona HTML bez zewnętrznych zasobów), `/api/state` (tytuł okna, stan zamrożenia), `/api/screen`
  (JPEG ≤720 px, odpytywany po wczytaniu poprzedniego), `/api/key?a=next|prev|freeze`.
- **Klawisze:** `SendInput` VK_RIGHT/VK_LEFT (extended) do okna na wierzchu.
- **Zamroź widok:** zrzut monitora z oknem na wierzchu, wyświetlany przez nieaktywujące się okno TopMost
  (`WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`, `MA_NOACTIVATE`) na osobnym wątku STA z DPI per-monitor.
  Klawisze dalej trafiają do prezentacji pod spodem. Telefon pokazuje wtedy okno prezentacji przez `PrintWindow`
  (`PW_RENDERFULLCONTENT`). Prezentacja dla uczniów przechwytuje monitor, więc uczniowie widzą zamrożony obraz.
- **Kody QR:** własny koder (`src/Pilot/QrCode.cs`): tryb bajtowy, poziom korekcji M, wersje 1–10, wybór maski
  według kar. Bez bibliotek zewnętrznych.

## 10. Pliki, rejestr, dzienniki

| Miejsce | Zawartość |
|---|---|
| `%APPDATA%\StraznikPracowni\konsola.key` | klucz konsoli (DPAPI, konto nauczyciela) |
| `%APPDATA%\StraznikPracowni\pracownia.json` | lista stanowisk, klucze agentów, MAC, kolejka poleceń, widok, ostatnie ustawienia |
| `%APPDATA%\StraznikPracowni\pilot.dat` | SSID, hasło hotspotu i klucz strony pilota (DPAPI) |
| `C:\Program Files\StraznikPracowni\` | program agenta i wypakowane moduły natywne |
| `HKLM\SOFTWARE\StraznikPracowni\Agent` | zaufane konsole, odcisk certyfikatu agenta, stan blokad |
| `HKLM\SOFTWARE\StraznikPracowni\BlockedPrograms` | zablokowane programy i ich oryginalne ACL |
| `C:\ProgramData\StraznikPracowni\agent.log` | dziennik agenta (do 1 MB) |

## 11. Budowanie ze źródeł

**Wymagania:** Windows 10/11 x64, .NET SDK (projekt SDK-style z `TargetFramework=net48`) oraz Visual Studio
z narzędziami C++ (MSVC) i Windows SDK 10.0.19041 lub nowszym (C++/WinRT) – tylko do modułów natywnych.

```powershell
# 1. Moduły natywne (opcjonalnie – gotowe pliki binarne są w repozytorium)
src\PodgladEkranu\build.cmd
src\CredentialProvider\build.cmd

# 2. Program
dotnet build src -c Release
# wynik: src\bin\Release\net48\StraznikPracowni.exe
```

Moduły natywne są kompilowane z `/O2 /GS /guard:cf /W4 /WX /MT` (statyczne CRT, brak zależności).
`StraznikScreen.exe` i `StraznikCP.dll` są osadzane w exe jako `EmbeddedResource`.

**Konwencje repozytorium:** pliki źródłowe z końcami linii CRLF na dysku (`.gitattributes` normalizuje do LF w repo),
komentarze i interfejs po polsku. Wersja w `src/StraznikPracowni.csproj` (`<Version>`), a znacznik kompilacji trafia
do `InformationalVersion` i służy do automatycznej aktualizacji agentów.

## 12. Struktura repozytorium

| Ścieżka | Zawartość |
|---|---|
| `README.md`, `LICENSE` | opis projektu i licencja MIT |
| `Gotowy/` | gotowy do użycia `StraznikPracowni.exe` |
| `docs/` | ta dokumentacja, zrzuty ekranu i `PLAN.md` – założenia projektu: podział ról, warunki, architektura, bezpieczeństwo |
| `src/` | projekt (`StraznikPracowni.csproj`, `app.manifest`), punkt wejścia (`Program.cs`, `App.xaml`) i okno główne (`MainWindow.xaml`) |
| `src/Strony/` | zakładki „Ten komputer” (`…Page.xaml`): Pulpit, WWW, Personalizacja, Konta, Programy, Pobieranie, Czyszczenie, Pilot, Pracownia |
| `src/Okna/` | okna dialogowe (`…Window.xaml`): polecenia dla sali, instalator agenta, menedżer plików, komunikaty |
| `src/Uslugi/` | logika lokalna (`…Service.cs`): zasady przeglądarek, personalizacja, konta, programy, czyszczenie, informacje o systemie |
| `src/Wyglad/` | motyw (`Theme.xaml`), animowane tło, styl okien, upuszczanie plików, pomocnicze funkcje interfejsu |
| `src/Pracownia/` | konsola i agent: protokół, klucze, instalator, polecenia agenta, strumienie obrazu, pliki, zasilanie |
| `src/Pilot/` | pilot w telefonie: hotspot, serwer HTTP, strona, zrzuty i zamrażanie, koder QR |
| `src/PodgladEkranu/` | `StraznikScreen.cpp` – przechwytywanie, kodowanie, dekodowanie i wyświetlanie obrazu |
| `src/CredentialProvider/` | `StraznikCP.cpp` – dostawca poświadczeń do zdalnego logowania |
| `src/Narzedzia/`, `src/Assets/`, `src/Fonts/` | osadzone zasoby: skrypt adresów stanowisk Veyon, ikony, czcionka Inter |

## 13. Ograniczenia i znane zachowania

- **Ctrl+Alt+Del** nie da się przekazać w sterowaniu zdalnym, bo Windows obsługuje go lokalnie.
- DXGI pozwala na kilka jednoczesnych przechwyceń jednego ekranu. Przy bardzo wielu podglądach jednego
  stanowiska kolejne mogą zgłosić `DXGI_ERROR_NOT_CURRENTLY_AVAILABLE`.
- **Zdalne logowanie** nie obsługuje kont logujących się wyłącznie PIN-em (Windows Hello).
- **Wake-on-LAN** wymaga włączenia w BIOS/UEFI. Działa w obrębie jednej podsieci (broadcast).
- Program nie jest podpisany cyfrowo. Przy włączonej *Inteligentnej kontroli aplikacji* trzeba ją wyłączyć
  oficjalnym przełącznikiem w Zabezpieczeniach Windows.
- Uczniowie z uprawnieniami administratora mogą zdjąć część blokad. Model zakłada konta standardowe.
- **Pilot:** `PrintWindow` może nie oddać obrazu niektórych aplikacji. „Zamroź widok” obejmuje monitor,
  na którym jest okno na wierzchu.
