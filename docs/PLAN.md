# Strażnik Pracowni – sterowanie z komputera nauczyciela (plan)

## Podział ról
- **Veyon** (już używany): prezentacja ekranu nauczyciela, podgląd i sterowanie komputerami,
  komunikaty, blokada ekranu, wylogowanie / wyłączanie.
- **Strażnik Pracowni**: wszystko, czego Veyon nie ma albo co chcemy mieć po swojemu –
  blokady stron i tapety zdalnie dla całej sali, stan stanowisk, w przyszłości przeglądanie
  folderów na komputerach uczniów, rozdawanie/zbieranie plików itp.

Dlaczego własny agent, a nie „Uruchom program” z Veyona: Veyon uruchamia program na koncie
zalogowanego ucznia (konto standardowe), a blokady wymagają uprawnień administratora.

## Warunki (sprawdzone 2026-10-20)
- 14 stanowisk + komputer nauczyciela, sieć kablowa `192.168.10.0/24`, grupa robocza (brak domeny).
- Sieć współdzielona z innymi urządzeniami szkoły; adresy z DHCP (mogą się zmieniać).
- Profil sieci „Publiczna”; ping działał po włączeniu reguły zapory → sieć nie izoluje komputerów.
- Wspólne konto administratora na stanowiskach; brak Deep Freeze.

## Architektura
Jeden plik `StraznikPracowni.exe` (.NET Framework 4.8), tryby:

| Uruchomienie | Rola |
|---|---|
| bez parametrów | okno: blokady lokalne + konsola pracowni (na PC nauczyciela) |
| `/install` | instaluje agenta: kopia do `C:\Program Files\StraznikPracowni`, usługa Windows, reguła zapory (tylko sieć lokalna), klucz publiczny nauczyciela |
| `/uninstall` | usuwa agenta, regułę zapory i zdejmuje wszystkie blokady |
| `/service` | agent – usługa Windows (konto systemowe, start z komputerem) |

## Bezpieczeństwo (zrobione w etapie 1)
- Połączenie TCP 47810 szyfrowane **TLS 1.2**, obie strony pokazują certyfikat (RSA 2048, własny podpis).
- Konsola przy pierwszym użyciu tworzy swój certyfikat; klucz prywatny zaszyfrowany DPAPI na koncie nauczyciela
  (`%APPDATA%\StraznikPracowni\konsola.key`). Publiczna część (`nauczyciel.cer`) trafia do instalatora agenta.
- Agent przy instalacji zapisuje odcisk SHA-256 klucza konsoli w HKLM (`SOFTWARE\StraznikPracowni\Agent`)
  i tworzy własny certyfikat w magazynie komputera. Polecenie od konsoli o innym kluczu → odpowiedź „brak dostępu”,
  nic nie jest wykonywane. TLS sprawdza, że konsola ma klucz prywatny, i chroni przed powtórzeniem.
- Konsola zapamiętuje klucz każdego agenta przy pierwszym połączeniu; zmiana → stan „Zmieniony klucz”
  i „Zaufaj ponownie” w menu kafelka.
- Zapora: TCP 47810 i UDP 47811 (wyszukiwanie) tylko z sieci lokalnej i tylko dla programu agenta.
- Instalacja bez pendrive'a: konsola udostępnia stronę http://<nauczyciel>:47812/ (HttpListener, reguła zapory tylko
  na czas udostępniania, tylko sieć lokalna). Plik do pobrania = program + dopisany na końcu certyfikat konsoli
  (AgentPackage); po uruchomieniu bez parametrów pokazuje okno instalacji agenta (AgentSetupWindow).
- Odinstalowanie (lokalne albo zdalne z menu kafelka) zdejmuje wszystkie blokady Strażnika.
- Tapeta zdalnie: agent (SYSTEM) odświeża pulpit zalogowanego ucznia procesem PowerShell na jego koncie (UserSession).
- Dziennik agenta: `C:\ProgramData\StraznikPracowni\agent.log`.

## Etapy
1. ✅ **Agent + konsola + blokady** (wersja 2.1.0) – instalacja/odinstalowanie, parowanie kluczem, wykrywanie komputerów
   w sieci (po nazwie, nie IP), tabela stanu (online, zalogowany użytkownik, blokady), blokada stron
   i tapety dla całej sali / zaznaczonych.
2. ✅ **Stan docelowy sali** (wersja 2.2.0: polecenie do wyłączonego komputera czeka w kolejce i wykonuje się po jego włączeniu; konsola sama aktualizuje agentów ze starszą kompilacją – znacznik build w InformationalVersion, op agent.update → aktualizacja.exe /apply-update) – komputer włączony później sam dostaje aktualne blokady; aktualizacja
   agentów z konsoli.
3. ✅ **Pliki** (wersja 2.3.0) – okno „Pliki” (kafelek → „Przeglądaj pliki…” albo przycisk „Pliki…” przy jednym
   zaznaczonym komputerze): dwa panele (komputer nauczyciela ↔ ucznia), kopiowanie plików i folderów w obie strony
   kawałkami po 4 MB z paskiem postępu i przerwaniem, pytanie „Zastąp / Pomiń istniejące”, nowy folder, zmiana nazwy,
   usuwanie (bez Kosza). Polecenia agenta fs.places/list/read/write/mkdir/rename/delete; agent nie pozwala usunąć ani
   przemianować katalogu głównego dysku, Windows, Program Files i C:\Users.
4. ✅ **Zasilanie** (wersja 2.4.0) – przycisk „Zasilanie…” (i „Włącz (Wake-on-LAN)” w menu kafelka): włączanie
   magicznym pakietem (MAC zapamiętany w pracownia.json z raportu agenta; broadcast na porty 9 i 7), wyłączenie /
   restart (shutdown.exe z odliczaniem i komunikatem dla ucznia), wylogowanie (komunikat WTSSendMessage + WTSLogoffSession),
   anulowanie zaplanowanego. Agent ~45 s po starcie i przed wyłączeniem przygotowuje Windows do WoL: wyłącza szybkie
   uruchamianie (HiberbootEnabled=0) i włącza „Wake on Magic Packet” na fizycznych kartach sieciowych. BIOS/UEFI – ręcznie.
   ✅ Wersja 2.5.0: „Otwórz stronę WWW…” (op web.open – rundll32 url.dll,FileProtocolHandler w sesji ucznia, tylko http/https),
   widok komputerów: duże kafelki / małe kafelki / lista (zapamiętany w pracownia.json), dwuwierszowy pasek akcji.
   ✅ Wersja 2.6.0: „Wyślij pliki…” – pliki/foldery z komputera nauczyciela na wszystkie zaznaczone komputery naraz
   (Pulpit / Dokumenty zalogowanego ucznia, Pulpit wspólny, własna ścieżka; opcjonalny podfolder; po 4 komputery
   równolegle; postęp dla każdego komputera). Skrypt wyłączania SAC: gdy Windows odmawia zmiany w rejestrze,
   otwiera oficjalny przełącznik w Zabezpieczeniach Windows.
   Później: skrypt wyłączania SAC usunięty (Defender oznaczał go jako zagrożenie) – zostały instrukcje dla
   oficjalnego przełącznika w Zabezpieczeniach Windows.
   ✅ Wersja 2.7.0: „Zaloguj…” – logowanie zaznaczonych komputerów na wybrane konto (hasło sprawdzane przed
   wylogowaniem). Od 2.7.1 bez restartu i bez zapisywania hasła: agent uruchamia na ekranie logowania pomocnika
   (/logon-input, konto systemowe, pulpit Winlogon), który wybiera kafelek konta i wpisuje hasło; agent czeka,
   aż konto się zaloguje. Konto z PIN-em (Windows Hello) – błąd z wyjaśnieniem.
   ✅ Wersja 2.8.0: własny dostawca poświadczeń (CredentialProvider\StraznikCP.dll, C++, build.cmd) wbudowany w exe.
   Agent rejestruje go przy starcie (HKLM\...\Authentication\Credential Providers\{408FC9E9-281B-40A3-B097-F5927981BA91}),
   usuwa przy odinstalowaniu. Bez zlecenia nie pokazuje kafelka; agent przekazuje konto i hasło potokiem
   \.\pipe\StraznikPracowniLogon (tylko SYSTEM), dostawca zgłasza autologowanie i oddaje dane Windows.
   Wpisywanie na ekranie (2.7.2) zostało jako zapas, gdy dostawca nie odpowie. „Zbierz prace…” – u ucznia okno wyboru JEDNEGO pliku (do 500 MB)
   z potwierdzeniem, plik trafia do folderu nauczyciela jako „KOMPUTER - konto - plik”. Menu PPM kafelka
   zawiera wszystkie akcje z paska; na pasku blokada/odblokowanie/otwieranie stron w menu „Strony WWW ▾”.
   ✅ 2.8.1: w oknie „Oddaj pracę” plik można przeciągnąć na pole.
   🧪 Wersja 2.9.0 (test, krok 1 podglądu): „Podgląd na żywo (test)” w menu PPM kafelka. Natywny
   PodgladEkranu\StraznikScreen.exe (C++, build.cmd, wbudowany w exe): u ucznia `capture [hw]` – DXGI Desktop
   Duplication → NV12 → H.264 Media Foundation (domyślnie koder programowy: 3–5 ms, ~60 kl/s; sprzętowy Intel QSV
   13–24 ms), u nauczyciela `view "nazwa"` – dekoder MS H.264 + procesor wideo Direct3D 11 (NV12→RGB i skalowanie
   kartą). Agent: op „screen.stream” przejmuje połączenie TLS, uruchamia pomocnika jako SYSTEM w sesji przy monitorze
   i przekazuje pakiety [u32 długość][typ][dane]; konsola: PING co 1 s (RTT), prośby o klatkę kluczową.
   Lokalnie: ~15–18 ms od przechwycenia do wyświetlenia (bez monitora), ~27% CPU ucznia przy ciągłym ruchu.
   Użytkownik: „działa, zdecydowanie lepiej niż Veyon”.
   🧪 2.9.1 (krok 2): „Steruj komputerem (test)” w menu PPM; w każdym podglądzie przełącznik w menu okna
   (PPM na pasku tytułu). Okno wysyła pakiety PkInput (12 B: rodzaj, flagi, x/y 0..65535 ekranu głównego, kółko,
   kod klawisza skan + vk); klawiaturę łapie hak WH_KEYBOARD_LL (Win, Alt+Tab idą do ucznia), mysz z okna
   (lokalny kursor ukryty nad obrazem). U ucznia pomocnik robi SendInput na aktywnym pulpicie (przełącza się sam:
   ekran logowania, UAC); po rozłączeniu puszcza wciśnięte klawisze/przyciski. Pełny ekran: F11 / Ctrl+Alt+Pause.
   Ctrl+Alt+Del nie da się przekazać (Windows obsługuje go lokalnie).
   ✅ 2.9.1 przetestowane przez użytkownika („działa świetnie”), commit 681189f.
   🧪 2.10.0 (krok 3a): przycisk „Podgląd pracowni” (obok przełącznika widoku) – jedno okno z miniaturami
   wszystkich komputerów (albo zaznaczonych). Uczeń: `capture thumb` – zmniejszanie kartą (mipmapy, 1/4 → 480×270),
   do 10 kl/s, 0,4 Mb/s, bez kursora, ~1–2% CPU. Konsola (ScreenWall.cs): połączenie „screen.stream” z mode=thumb do
   każdego stanowiska, ponawianie co 5 s, PING co 5 s; okno `wall` (C++): dekoder na kafelek, jeden procesor wideo
   D3D11, napisy Direct2D; dwuklik = pełny podgląd, PPM = podgląd/sterowanie, F11 = pełny ekran.
   Uwaga: Windows pozwala tylko na kilka jednoczesnych przechwyceń jednego ekranu (DXGI_ERROR_NOT_CURRENTLY_AVAILABLE).
   ✅ 2.10.0/2.10.1 przetestowane („Działa”), commity 4730bc5, ee6d492.
   🧪 2.11.0 (krok 3b): „Prezentacja…” (pasek i menu PPM kafelka) – okno wyboru „Cały ekran” (monitory z miniaturami)
   albo „Jedno okno” (okna z paska zadań, miniatury PrintWindow; odświeżane co 2 s). Zawsze pełny ekran u ucznia
   z blokadą myszy i klawiatury. Natywnie: `capture monitor X Y` (wybór wyjścia DXGI po lewym górnym rogu, piksele
   fizyczne – działa też dla monitora na drugiej karcie) i `capture window HWND` (Windows.Graphics.Capture, C++/WinRT
   z SDK 19041; procesor wideo skaluje okno z zachowaniem proporcji do stałego 1920×1080, więc zmiana rozmiaru okna
   nie psuje kodera; zamknięcie okna kończy prezentację z komunikatem). „Blokada ▾” (zablokuj / odblokuj ekran),
   różowy znacznik „Ekran: zablokowany”. Konsola (ScreenBroadcast.cs): jeden lokalny `capture`, ten sam strumień do
   każdego stanowiska połączeniem „screen.show”; kolejka do 20 klatek na stanowisko – gdy nie nadąża, zaległości
   wyrzucane i czeka na klatkę kluczową (prośby zbierane, najwyżej co 400 ms); PING co 5 s (agent odpowiada PONG),
   ponawianie co 5 s. Okienko „Trwa prezentacja” (BroadcastWindow) – WDA_EXCLUDEFROMCAPTURE, uczniowie go nie widzą;
   konsola minimalizuje się, gdy leży na prezentowanym monitorze. Agent (ScreenDisplay.cs): pomocnik `display`
   (SYSTEM, sesja przy monitorze) – 1 blokada (czarne okno na cały pulpit wirtualny, kłódka + komunikat),
   2 obraz nauczyciela na pełnym ekranie (+ czarne tło na innych monitorach), 3 w oknie (nieużywane przez konsolę);
   w 1–2 haki LL blokują mysz i klawiaturę (zdarzenia wstrzyknięte przechodzą – sterowanie z konsoli działa).
   Okna co 1 s wracają na wierzch; strażnik co 2 s uruchamia pomocnika ponownie (np. po wylogowaniu). Blokada trwa
   do odblokowania albo restartu agenta; po prezentacji stanowisko wraca do poprzedniego stanu. Status: „screenLocked”.
   ✅ 2.11.0 przetestowane („działa super”), commit 3676ddc; pasek „Prezentujesz…” jak w Teams.
   🧪 2.11.1: kursor ucznia ukryty w czasie prezentacji i blokady (WM_SETCURSOR + przesunięcie kursora o piksel,
   bo przy zablokowanej myszy Windows sam nie odświeża kształtu). Pasek akcji: „Pliki ▾” (Wyślij pliki… / Zbierz
   prace…) zamiast dwóch przycisków; „Przeglądaj pliki” tylko w menu PPM kafelka. Menu PPM pogrupowane w podmenu:
   Blokada ekranu ▸, WWW ▸, Pliki ▸ (wyślij / zbierz / przeglądaj), Zarządzaj ▸ (usuń z listy, odinstaluj agenta).
   ✅ 2.11.1 przetestowane, commit 02366f0.
   🧪 2.11.2: „Zaloguj…” odblokowuje też ekran blokady Windows (sesja tego samego konta zablokowana po bezczynności –
   wcześniej agent odpowiadał „już zalogowane” i nic nie robił). Dostawca poświadczeń obsługuje CPUS_UNLOCK_WORKSTATION
   (KerbWorkstationUnlockLogon); agent sprawdza blokadę przez WTSSessionInfoEx (SessionFlags 0 = zablokowana),
   status „sessionLocked”, na kafelku „Foto · ekran blokady Windows”. Zapas: wpisywanie hasła na ekranie.
   ✅ 2.11.2 przetestowane, commit eb02e2e.
   🧪 2.11.3: opóźnienie prezentacji 2–3 s. Pomiary na PC nauczyciela: przechwycenie+kodowanie 35–50 ms, dekoder
   3–6 ms (tryb testowy `dectest`) – zaległość rosła w buforach TCP (Windows powiększa okno odbioru do kilku MB, gdy
   uczeń choć trochę nie nadąża; konsola tego nie widzi). Teraz: agent odbiera na bieżąco do kolejki 8 klatek (osobny
   wątek pisze do pomocnika), przy zatorze wyrzuca zaległe i prosi o klatkę kluczową; bufor odbioru 256 KB, konsola
   wysyła z buforem 128 KB i kolejką 10 klatek. Dziennik agenta: „komputer nie nadążał – pominięto N klatek”.
   🧪 2.12.0: „Personalizacja…” zamiast „Tapeta…” – okno z zakładkami Ekran i uśpienie / Motyw systemu /
   Pasek zadań / Tapeta (odczyt bieżących ustawień z pierwszego włączonego komputera: `personalize.get`; zapis:
   `personalize.screen|theme|taskbar` + `wallpaper`, każda zakładka osobno, okno zostaje otwarte; wyłączone
   komputery dostają zmiany po włączeniu). Agent używa PersonalizationService (wszystkie konta, opcjonalna blokada)
   i odświeża sesję ucznia (WM_SETTINGCHANGE ImmersiveColorSet/TraySettings, SPI wygaszacza).
   „Zasilanie”: tylko natychmiastowe akcje (bez odliczania, komunikatu i „Anuluj zaplanowane”) + „Zaloguj na konto”
   (przycisk „Zaloguj…” usunięty z paska i menu kafelka).
   🧪 2.12.1: odczyt stanu w agencie z gałęzi HKU\<SID> konta zalogowanego przy monitorze (wcześniej HKCU konta
   SYSTEM = wartości domyślne); faktyczny stan ma pierwszeństwo przed zapamiętanym wyborem, zasady komputera też.
   🧪 2.12.2: ukrywanie widżetów zdalnie = „nieautoryzowana operacja”. Zasady komputera w SetTaskbar zapisywane
   osobno (odmowa przy jednej = ostrzeżenie z typem wyjątku, reszta się wykonuje); agent loguje pełny wyjątek.
   🧪 2.12.3: przyczyna – UCPD (Windows 11 26H2) blokuje programom zapis HKLM\...\Dsh i TaskbarDa. Obejście
   zgodne z zaleceniem Microsoftu: lokalne zasady grupy (IGroupPolicyObject, Registry.pol) + RefreshPolicyEx –
   wartość zapisuje sam klient zasad grupy (Pracownia/LocalGroupPolicy.cs). UCPD nie jest wyłączany.
   ✅ 2.12.3 przetestowane, commit 0f14b52 (punkt powrotu).
   🧪 2.13.0: „Zarządzaj ▾” na pasku (i w menu kafelka → Zarządzaj): zakładki Konta / Programy / Pobieranie /
   Czyszczenie otwierane w oknie RemoteManageWindow dla zaznaczonych (włączonych) komputerów. Te same strony
   z RemoteScope (null = lokalnie). Agent: ManageCommands (accounts.list/create/update/delete/unlock,
   programs.list[+ikony PNG]/startup/block/unblock, cleanup.run – konta po nazwie, tylko standardowe).
   Dto = publiczne pola ↔ JSON. Konta: lista scalona po nazwie („na 3 z 4”), zmiany na komputerach z kontem.
   Programy: tylko jeden komputer, dwuklik → okno plików w folderze programu. Pobieranie: „zainstalowany na N z M”,
   „Pobierz” = web.open u uczniów, baner „Odblokuj strony”; bez narzędzi nauczyciela (farma, Veyon hosts).
   ✅ 2.13.0 commit 5afc2d0.
   🧪 2.14.0: duże kafelki Pracowni – zamiast ikony podgląd ekranu (JPEG 480×270 ~16 KB co 4 s; małe kafelki i lista – miniatura 54×30 / 50×28,
   okno niezminimalizowane). Agent: screen.snap → StraznikScreen.exe snap (DXGI + mipmapy + WIC JPEG, ~0,3 s).
   ✅ 2.14.0: podgląd ekranów także na małych kafelkach i liście; mniejsze marginesy kafelków; pasek akcji bez ikon,
   zawsze w jednym wierszu (ciaśniejszy, gdy brak miejsca); ciemne menu kontekstowe w całej aplikacji (Theme.xaml);
   Wyłącz / Uruchom ponownie = InitiateShutdown z SHUTDOWN_INSTALL_UPDATES (oczekujące aktualizacje), zapas shutdown.exe.
   ✅ 2.14.1: prezentacja – u ucznia dekodowanie sprzętowe H.264 (DXVA, D3D11, klatka zostaje na karcie; zapas: programowe)
   i wyświetlanie tylko najnowszej klatki (gdy w potoku czekają następne – tylko dekodowanie). Powód: agent STANOWISKO1
   „pominięto 1043 klatek” w 36 s – programowe dekodowanie + kopia 3 MB/klatkę nie wyrabiały 60 kl/s (narastające
   opóźnienie, potem przeskok). Agent zapisuje w dzienniku, który dekoder zadziałał.
   ✅ 2.14.2: .gitattributes (LF w repo, CRLF na dysku). Kafelki: stałe połączenie screen.stream mode=snaps
   (StraznikScreen „snap loop 1000”: JPEG tylko po zmianie ekranu, najwyżej 1/s; pierwszy obraz od razu – przy
   nieruchomym ekranie przez GDI); agenci < 2.14.2 – jak dotąd screen.snap co 4 s. Prezentacja: przygotowanie okna
   i dekodera w osobnym wątku, klatki w tym czasie wyrzucane, start od klatki kluczowej (bez zapchania kolejki agenta).
   ✅ 3.0.0: nowa wersja główna – podsumowanie zmian 2.12–2.14.2 (zdalne zarządzanie, podglądy na kafelkach, płynna prezentacja).
   ✅ 3.1.0: Pobieranie → Grafika → Pozostałe programy: „Ścieżki” (github.com/KulawiakCKZiU/Curves). Zdalnie „Zainstaluj”:
   agent (programs.install) czyta latest.yml z najnowszego wydania, pobiera instalator do %ProgramData%\StraznikPracowni\Instalatory
   (zapis tylko SYSTEM/administratorzy), sprawdza SHA-512 i uruchamia „/S” na koncie zalogowanego ucznia (instalator per-user).
   Agent widzi też programy zainstalowane „dla użytkownika” (HKU\<SID ucznia>) – „Zainstalowany na X z Y”.
   ✅ 3.2.0: Pilot w telefonie (menu „Ten komputer”): hotspot Windows „Straznik-Pilot” (hasło losowe, DPAPI),
   strona http://192.168.137.x:47814/?k=klucz – podgląd ekranu, Wstecz/Dalej (←/→ w oknie na wierzchu),
   „Zamroź widok” (nieruchomy zrzut na wierzchu monitora z prezentacją; telefon widzi okno spod spodu).
   Kody QR bez bibliotek (Pilot/QrCode.cs). Strona odpowiada tylko w sieci hotspotu.
   ✅ 3.2.1: Poprawka migania ekranu nauczyciela u uczniów: zegar co 1 s wynosił czarne okno blokady nad obraz
   i dopiero potem obraz z powrotem (czasem widać było czarną klatkę). Teraz blokada leży zawsze tuż pod obrazem,
   a kolejność okien zmienia się tylko, gdy coś widocznego naprawdę je zasłoniło.
   ✅ 3.3.0: WinRAR w Pobieraniu (Zarządzanie → Programy narzędziowe). Zdalnie „Zainstaluj” = programs.installMachine:
   agent bierze najnowszy polski instalator z rarlab.com, sprawdza podpis Authenticode (win.rar GmbH) i instaluje „/S”
   jako SYSTEM dla wszystkich kont (bez logowania ucznia); ta sama wersja już jest – nic nie robi.
   Przeciąganie plików z Eksploratora do „Wyślij pliki” (program jako administrator – UIPI blokowało OLE drag&drop):
   WM_DROPFILES przepuszczony filtrem okna (Wyglad/FileDrop.cs). Porządek w repozytorium: kod w src/ (Okna, Strony,
   Uslugi, Wyglad, Pracownia, Pilot…), PLAN.md w docs/, w katalogu głównym tylko README, LICENSE, Gotowy, docs, src.
5. **Dalej** – „Rozdaj / Zbierz prace” jednym kliknięciem dla całej sali (wrócimy później); test zdalnych zakładek z 2.13.0 na stanowiskach.
   ❌ Tryby sali (Lekcja/Sprawdzian/Wolne) i harmonogram – rezygnacja (decyzja 10.12.2026).
