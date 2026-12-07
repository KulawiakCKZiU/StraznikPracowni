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
- Konsola przy pierwszym uruchomieniu tworzy parę kluczy (ECDSA P-256); klucz prywatny zaszyfrowany (DPAPI) na koncie nauczyciela.
- Klucz publiczny trafia na pendrive razem z `.exe`; `/install` zapisuje go na stanowisku.
- Każde polecenie: agent wysyła losowe „wyzwanie”, konsola je podpisuje → polecenia nie da się podrobić ani powtórzyć; działa niezależnie od zegarów.
- Zapora: port agenta dostępny wyłącznie z sieci lokalnej. Profil sieci zostaje „Publiczna”.

## Etapy
1. **Agent + konsola + blokady** – instalacja/odinstalowanie, parowanie kluczem, wykrywanie komputerów
   w sieci (po nazwie, nie IP), tabela stanu (online, zalogowany użytkownik, blokady), blokada stron
   i tapety dla całej sali / zaznaczonych.
2. **Stan docelowy sali** – komputer włączony później sam dostaje aktualne blokady; aktualizacja
   agentów z konsoli.
3. **Pliki** – przeglądanie folderów na stanowiskach, pobieranie prac uczniów, rozdawanie plików.
4. **Dalej** – tryby (Lekcja/Sprawdzian/Wolne), harmonogram, kolejne pomysły.
