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

## Bezpieczeństwo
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
