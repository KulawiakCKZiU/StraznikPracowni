# Strażnik Pracowni – przewodnik dla nauczyciela

Ten przewodnik opisuje prostym językiem, co potrafi Strażnik Pracowni i jak z niego korzystać na lekcji.
Opis techniczny jest w osobnym pliku: [Dokumentacja techniczna](TECHNICZNA.md).

## Spis treści

1. [Jak to działa – w dwóch zdaniach](#1-jak-to-działa--w-dwóch-zdaniach)
2. [Pierwsze uruchomienie](#2-pierwsze-uruchomienie)
3. [Zakładka Pracownia – cała sala w jednym oknie](#3-zakładka-pracownia--cała-sala-w-jednym-oknie)
4. [Polecenia dla całej sali](#4-polecenia-dla-całej-sali)
5. [Zakładki „Ten komputer”](#5-zakładki-ten-komputer)
6. [Pilot w telefonie](#6-pilot-w-telefonie)
7. [Nowa pracownia, nowy komputer, odinstalowanie](#7-nowa-pracownia-nowy-komputer-odinstalowanie)
8. [Pytania i problemy](#8-pytania-i-problemy)

---

## 1. Jak to działa – w dwóch zdaniach

Na komputerze nauczyciela uruchamiasz **Strażnika**, czyli konsolę. Na każdym komputerze ucznia działa
mały **agent**, który słucha poleceń **tylko z Twojego komputera**. Nikt inny, nawet z tym samym programem,
nie może nim sterować.

Program to jeden plik: `StraznikPracowni.exe`. Ten sam plik jest konsolą u nauczyciela i agentem u uczniów.

> **Ważne:** uczniowie powinni pracować na **kontach standardowych**, czyli nie administratora.
> Administrator może sam zdjąć większość blokad.

---

## 2. Pierwsze uruchomienie

### Na komputerze nauczyciela

1. Uruchom `StraznikPracowni.exe` i potwierdź uprawnienia administratora.
2. Przy pierwszym uruchomieniu program tworzy **klucz tego komputera**. Po nim agenci rozpoznają,
   że polecenia przychodzą od Ciebie.

### Na komputerach uczniów – instalacja agenta

Kliknij **Pracownia → Instalator agenta**. Agenta zainstalujesz na dwa sposoby:

![Instalator agenta](img/instalator-agenta.png)

**A. Link w sieci szkolnej** (najwygodniejszy)

1. Włącz przełącznik **Udostępniaj** i kliknij **Kopiuj**.
2. Na komputerze ucznia naciśnij **Win + R**, wklej polecenie i naciśnij Enter.
3. Potwierdź hasło administratora i kliknij **Zainstaluj agenta**.
4. Gdy skończysz, wyłącz udostępnianie.

**B. Folder na pendrive**

1. Kliknij **Utwórz folder**. Na pulpicie pojawi się folder z programem i plikiem `Zainstaluj agenta.cmd`.
2. Skopiuj go na pendrive i uruchom `Zainstaluj agenta.cmd` na każdym komputerze ucznia.

Po instalacji wróć do zakładki **Pracownia** i kliknij **Odśwież**.

> **„Zasady kontroli aplikacji zablokowały ten plik”?** Na tym komputerze włączona jest
> *Inteligentna kontrola aplikacji* systemu Windows. Wyłączysz ją w **Zabezpieczenia Windows → Kontrola aplikacji
> i przeglądarki → Ustawienia Inteligentnej kontroli aplikacji → Wyłączone**. Instrukcja jest też na stronie dla ucznia.

---

## 3. Zakładka Pracownia – cała sala w jednym oknie

![Pracownia – duże kafelki](img/pracownia-kafelki.png)

Każdy komputer ucznia to jeden **kafelek**. Kafelek pokazuje:

- **podgląd ekranu ucznia**, odświeżany na bieżąco;
- **stan**: *Włączony*, *Wyłączony* (z godziną, kiedy był ostatnio widziany) albo *Zmieniony klucz*;
- **zalogowanego ucznia**, obciążenie procesora i pamięci oraz czas pracy;
- **ikony blokad**: ustawienia ekranu, motyw, pasek zadań, tapeta, strony WWW (czerwona także przy blokadzie całego internetu) i pamięci USB.

| Kolor ikony | Znaczenie |
|---|---|
| 🟢 zielony | odblokowane |
| 🟠 pomarańczowy | strony WWW zablokowane, ale z listą dozwolonych stron |
| 🔴 czerwony | zablokowane |

Różowa kłódka albo napis **„Ekran: zablokowany”** oznacza, że ekran ucznia jest teraz zablokowany.

**Zaznaczanie:** kliknij kafelek, żeby go zaznaczyć, albo użyj **Zaznacz wszystkie**. Polecenia z paska na dole
trafiają **tylko do zaznaczonych** komputerów.

**Widoki:** w prawym górnym rogu przełączasz duże kafelki, małe kafelki i listę.

![Widok listy](img/pracownia-lista.png)

**Prawy przycisk myszy na kafelku** otwiera menu ze wszystkimi poleceniami dla tego jednego komputera,
np. *Podgląd na żywo*, *Steruj komputerem*, *Przeglądaj pliki…* albo *Włącz (Wake-on-LAN)*.

**Podgląd pracowni** otwiera jedno duże okno z ekranami wszystkich komputerów, płynnie, do 10 klatek na sekundę.
Dwuklik na miniaturze otwiera pełny podgląd tego ucznia, a **F11** włącza pełny ekran.

### Podgląd na żywo i sterowanie

- **Podgląd na żywo** pokazuje ekran ucznia w oknie, płynnie (60 kl./s) i z bardzo małym opóźnieniem.
- **Steruj komputerem** przekazuje uczniowi Twoją mysz i klawiaturę, np. żeby pomóc mu w zadaniu.
  Działa nawet na ekranie logowania i przy okienkach „Czy zezwolić na zmiany” (UAC).
- **F11** albo **Ctrl+Alt+Pause** włącza i wyłącza pełny ekran.
- Skrótu **Ctrl+Alt+Del** nie da się przekazać, bo Windows zawsze obsługuje go lokalnie.
- W prawym górnym rogu obrazu są przyciski **Zrzut** i **Nagraj**. Zrzut zapisuje obraz okna jako PNG w folderze
  *Obrazy\Strażnik Pracowni*. Nagraj zapisuje film MP4 w folderze *Wideo\Strażnik Pracowni*; drugi klik
  (**Zatrzymaj**, z licznikiem czasu) kończy nagranie. Zrzut i film obejmują pasek tytułu z nazwą stanowiska,
  a nazwa pliku to stanowisko, data i godzina. Same przyciski nie trafiają do obrazu ani do sterowania uczniem.
  Zamknięcie okna w trakcie nagrywania poprawnie zapisuje film. Na pełnym ekranie (F11) paska tytułu nie ma,
  więc nie będzie go też na nagraniu.

### Polecenia dla wyłączonych komputerów

Gdy wydasz polecenie, np. blokadę stron, a któryś komputer jest wyłączony, polecenie **czeka w kolejce**.
Komputer wykona je sam zaraz po włączeniu. Sala zawsze wraca do ustawionego przez Ciebie stanu.

### Aktualizacja agentów

Po podmianie programu na nowszą wersję konsola **sama aktualizuje** agentów na komputerach uczniów,
gdy się z nimi połączy. Nie trzeba niczego instalować ponownie.

---

## 4. Polecenia dla całej sali

Pasek na dole zakładki Pracownia: **Prezentacja · Blokada ▾ · WWW ▾ · Personalizacja · Zasilanie · Pliki ▾ · Zarządzaj ▾**.

### Prezentacja

![Prezentacja](img/prezentacja.png)

Pokazujesz uczniom **cały swój ekran** (wybierasz monitor) albo **jedno okno**, np. tylko prezentację,
bez reszty pulpitu.

- Uczniowie widzą obraz na pełnym ekranie, a ich **mysz i klawiatura są zablokowane**.
- U Ciebie pojawia się mały pasek **„Prezentujesz…”** z przyciskiem zakończenia. Uczniowie go nie widzą.
- Po zakończeniu komputery uczniów wracają do tego, co było wcześniej.

### Blokada ekranu

**Blokada ▾ → Zablokuj ekran** wyświetla uczniom czarny ekran z kłódką i blokuje mysz i klawiaturę.
Przydaje się, gdy chcesz, żeby klasa słuchała. **Odblokuj ekran** przywraca pracę.

### Blokada pamięci USB

**Blokada ▾ → Zablokuj pamięci USB** sprawia, że pendrive'y, dyski zewnętrzne, telefony podłączone jako pamięć
i płyty są niedostępne dla wszystkich kont. Mysz, klawiatura, słuchawki i kamera działają normalnie, także nowo
podłączone. Pendrive, który był już włożony, trzeba wyjąć i włożyć ponownie. Blokada działa po restarcie,
a **Odblokuj pamięci USB** ją zdejmuje.

### WWW – blokada stron

![Blokada stron](img/blokada-stron.png)

- **Zablokuj strony…** blokuje internet w przeglądarkach Chrome, Edge, Firefox i Opera. Możesz wpisać
  **strony dozwolone**, np. `wikipedia.org`, po jednej w linii.
- Opcja **Zamknij otwarte przeglądarki** sprawia, że blokada działa od razu.
- **Odblokuj strony** zdejmuje blokadę.
- **Otwórz stronę WWW…** otwiera podany adres w przeglądarce u wszystkich zaznaczonych uczniów.

Blokada działa na wszystkich kontach i po restarcie komputera.

### WWW – blokada całego internetu

**WWW ▾ → Zablokuj cały internet…** wyłącza internet dla **wszystkich programów**, nie tylko przeglądarek:
gier, komunikatorów, przeglądarek przyniesionych na pendrivie. Robi to Zapora Windows, więc uczeń bez konta
administratora jej nie wyłączy. Sieć szkolna działa dalej: podgląd, prezentacja, pliki i drukarki.
Dozwolonych stron tu nie ma. Jeśli uczniowie mają mieć dostęp tylko do wybranych stron, użyj blokady stron.
**Odblokuj internet** zdejmuje blokadę. Przydaje się np. na sprawdzian.

### Personalizacja

![Personalizacja zdalna](img/personalizacja-zdalna.png)

Cztery zakładki: **Ekran i uśpienie**, **Motyw systemu** (jasny lub ciemny), **Pasek zadań**
(wyszukiwanie, widok zadań, widżety) i **Tapeta**. Przełącznik **Blokada zmiany** sprawia, że uczeń nie zmieni
tych ustawień, bo Windows je wyszarzy.

Rada: żeby ekrany w sali nie gasły w trakcie lekcji, ustaw wyłączanie ekranu i uśpienie na **„Nigdy”**.

### Zasilanie

![Zasilanie](img/zasilanie.png)

- **Włącz** – budzi komputery przez sieć (Wake-on-LAN). Musi to być włączone w BIOS/UEFI komputera.
  Program zapamiętuje adres karty sieciowej, gdy komputer pierwszy raz zgłosi się z agentem.
- **Wyłącz** i **Uruchom ponownie** – razem z instalacją oczekujących aktualizacji Windows.
- **Wyloguj ucznia** – komputer zostaje włączony.
- **Zaloguj na konto** – loguje wybrane konto na zaznaczonych komputerach, np. konto `uczen` na początku lekcji.
  Hasło jest najpierw sprawdzane i **nigdzie nie jest zapisywane**. Odblokowuje też ekran blokady Windows.
  Nie działa z kontami, które logują się tylko kodem PIN.

> Wyłączenie, restart i wylogowanie działają od razu. Niezapisana praca ucznia przepadnie.

### Pliki

**Wyślij pliki…** – rozsyła pliki i foldery na wszystkie zaznaczone komputery naraz:
na pulpit ucznia, do jego Dokumentów, na pulpit wspólny albo do wybranego folderu, opcjonalnie do podfolderu.

![Wyślij pliki](img/wyslij-pliki.png)

**Zbierz prace…** – u każdego ucznia otwiera się okno **„Oddaj pracę”**. Uczeń wybiera albo przeciąga
**jeden plik** (do 500 MB) i potwierdza. Prace trafiają do wybranego folderu na Twoim komputerze z nazwami
`KOMPUTER - konto - plik`. Na bieżąco widzisz, kto już oddał pracę.

![Zbierz prace](img/zbierz-prace.png)

**Przeglądaj pliki…** (menu kafelka) – menedżer plików z dwoma panelami: Twój komputer i komputer ucznia.
Kopiowanie w obie strony, nowy folder, zmiana nazwy i usuwanie. Folderów systemowych nie da się usunąć.

### Zarządzaj

Otwiera dla zaznaczonych komputerów te same strony, które opisuje [rozdział 5](#5-zakładki-ten-komputer):
**Konta użytkowników, Programy, Pobieranie, Czyszczenie**. Zmiany wykonują się na wszystkich zaznaczonych
komputerach naraz, np. utworzenie konta `egzamin` na całej sali jednym kliknięciem.

W menu kafelka znajdziesz też **Usuń z listy** i **Odinstaluj agenta**. Odinstalowanie zdejmuje wszystkie blokady.

---

## 5. Zakładki „Ten komputer”

Te zakładki działają na **komputerze, przy którym siedzisz**. Strażnika możesz więc uruchomić też na pojedynczym
komputerze, bez pracowni.

### Pulpit

![Pulpit](img/pulpit.png)

Najważniejsze informacje o komputerze: nazwa, wersja Windows, adres IP (kliknij, żeby skopiować), obciążenie
procesora, pamięci i dysku, czas pracy. Poniżej stan ochrony: przeglądarek, tapety i liczba kont.

### WWW

![WWW](img/www.png)

Blokada stron internetowych na tym komputerze, dla wszystkich kont, z listą stron dozwolonych.

### Personalizacja

![Personalizacja](img/personalizacja.png)

Te same ustawienia co w wersji zdalnej: ekran i uśpienie, motyw, pasek zadań, tapeta, z opcjonalną blokadą zmiany.

### Konta użytkowników

![Konta](img/konta.png)

Dodawanie, edycja i usuwanie lokalnych kont, zmiana hasła i typu konta (uczeń lub administrator).
Możesz też odblokować konto zablokowane po zbyt wielu błędnych hasłach.

### Programy

![Programy](img/programy.png)

Lista zainstalowanych programów z wersją, rozmiarem i datą instalacji. Przy każdym programie możesz:

- włączyć albo wyłączyć **autostart**;
- **zablokować uruchamianie** dla kont uczniów, np. gier. Administrator nadal może uruchomić program.

### Pobieranie

![Pobieranie](img/pobieranie.png)

Zestaw programów do zajęć (grafika, informatyka, zarządzanie). Przyciski otwierają **oficjalne strony producentów**.
Zielony znacznik **„Zainstalowany”** pokazuje wersję, która już jest na komputerze. W wersji zdalnej widać,
na ilu komputerach program jest zainstalowany. Niektóre programy da się zainstalować zdalnie na całej sali
jednym kliknięciem (przycisk **„Zainstaluj”**):

- **„Ścieżki”** – instalują się na koncie zalogowanego ucznia;
- **WinRAR** i **7-Zip** (Zarządzanie → Programy narzędziowe) – instalują się dla wszystkich kont, nikt nie musi być zalogowany.
  Agent pobiera najnowszą polską wersję ze strony producenta i instaluje ją tylko wtedy, gdy instalator ma ważny podpis
  cyfrowy producenta. Tam, gdzie ta wersja już jest, nic się nie zmienia.

### Czyszczenie

![Czyszczenie](img/czyszczenie.png)

Przygotowanie komputera na nowy rok szkolny:

- usunięcie kont uczniów razem z plikami albo wyczyszczenie samych plików;
- opcjonalnie wyczyszczenie danych przeglądarek: historii, haseł i ciasteczek;
- opróżnienie Kosza, usunięcie plików tymczasowych i wyczyszczenie folderów publicznych.

Programy zainstalowane dla całego komputera, np. Adobe, Blender czy Office, **zostają**.
Konta administratorów i Twoje konto nigdy nie są ruszane.

---

## 6. Pilot w telefonie

Przełączaj slajdy telefonem, chodząc po sali. Nie musisz instalować aplikacji ani znać hasła do szkolnego Wi-Fi.

![Pilot w telefonie – komputer](img/pilot.png)

1. Otwórz **Pilot w telefonie** i kliknij **Włącz pilota**. Komputer utworzy własną sieć Wi-Fi
   **„Straznik-Pilot”** (hotspot Windows).
2. **Kod 1** – zeskanuj aparatem telefonu i połącz się z siecią.
3. **Kod 2** – zeskanuj i otwórz stronę pilota. Możesz dodać ją do ekranu głównego telefonu.
4. Kliknij raz w prezentację na komputerze, żeby była na wierzchu.

![Pilot w telefonie – telefon](img/pilot-telefon.png)

- U góry strony jest **podgląd ekranu** z prezentacją.
- **Wstecz** i **Dalej** przełączają slajdy, czyli naciskają strzałki ← i →.
- **Zamroź widok** – projektor i komputery uczniów zostają na bieżącym obrazie, a Ty w telefonie przechodzisz dalej,
  np. do slajdu z odpowiedziami. Niebieska śnieżynka na podglądzie przypomina, że widok jest zamrożony.
  **Odmroź widok** – wszyscy znowu widzą aktualny slajd.

Pilot działa z PowerPointem, PDF-em na pełnym ekranie i prezentacjami w przeglądarce.
Przycisk **Nowe hasło i nowy kod** odcina wszystkie wcześniej połączone telefony.

> Do pilota potrzebna jest karta Wi-Fi z obsługą hotspotu. Ma ją większość laptopów i wiele komputerów stacjonarnych z Wi-Fi.

---

## 7. Nowa pracownia, nowy komputer, odinstalowanie

**Inna pracownia:** wystarczy skopiować `StraznikPracowni.exe`. Na nowym komputerze nauczyciela uruchom program
i zainstaluj agentów jak w [rozdziale 2](#2-pierwsze-uruchomienie). Stara pracownia działa dalej bez zmian.
Jeden agent może słuchać kilku komputerów nauczycieli, jeśli zainstalujesz go z każdego z nich.

**Przeinstalowanie Windows u nauczyciela:** klucz komputera jest zaszyfrowany na Twoim koncie Windows i nie da się
go przenieść. Po przeinstalowaniu zainstaluj agentów ponownie z nowej konsoli.

**Odinstalowanie agenta:** z menu kafelka (*Zarządzaj → Odinstaluj agenta*) albo na komputerze ucznia poleceniem
`StraznikPracowni.exe /uninstall`. Zawsze zdejmuje wszystkie blokady Strażnika.

---

## 8. Pytania i problemy

**Komputer jest „Wyłączony”, choć działa.** Sprawdź, czy jest w tej samej sieci co komputer nauczyciela
i kliknij **Odśwież**. Agent działa jako usługa Windows *Straznik Pracowni - agent*. Dziennik agenta:
`C:\ProgramData\StraznikPracowni\agent.log`.

**Stan „Zmieniony klucz”.** Agent pokazał inny klucz niż zapamiętany, np. po ponownej instalacji Windows
u ucznia. Jeśli wiesz, skąd zmiana, wybierz w menu kafelka **Zaufaj ponownie**.

**Wake-on-LAN nie budzi komputera.** Włącz *Wake on LAN* w BIOS/UEFI komputera. Resztę, czyli ustawienia karty
sieciowej i wyłączenie szybkiego uruchamiania, agent ustawia sam.

**Uczeń zdjął blokadę.** Prawie na pewno ma konto administratora. Zmień je na standardowe w *Konta użytkowników*.

**„Zaloguj na konto” nie działa.** Konto musi mieć zwykłe hasło albo nie mieć hasła. Logowanie samym PIN-em
(Windows Hello) nie jest obsługiwane.
