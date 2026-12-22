<div align="center">

# 🛡️ Strażnik Pracowni

**Jeden program do prowadzenia szkolnej pracowni komputerowej – z komputera nauczyciela.**

Podgląd ekranów uczniów, prezentacja na wszystkie komputery, blokada stron, internetu, USB i ekranu,
rozsyłanie i zbieranie plików, zdalne logowanie, włączanie i wyłączanie sali,
a do tego pilot prezentacji w telefonie – w jednym pliku `.exe`, bez serwera i bez chmury.

![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows)
![.NET Framework 4.8](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4)
![C++](https://img.shields.io/badge/C%2B%2B-Direct3D%2011%20%C2%B7%20Media%20Foundation-00599C)
![Wersja](https://img.shields.io/badge/wersja-3.5.1-ff4fa3)
![Licencja MIT](https://img.shields.io/badge/licencja-MIT-green)
![Zbudowano z Claude Code](https://img.shields.io/badge/zbudowano%20z-Claude%20Code-D97757?logo=claude&logoColor=white)

**[⬇️ Pobierz najnowszą wersję](https://github.com/KulawiakCKZiU/StraznikPracowni/releases/latest/download/StraznikPracowni.exe)** · [wszystkie wydania](https://github.com/KulawiakCKZiU/StraznikPracowni/releases)

![Zakładka Pracownia – podgląd ekranów wszystkich komputerów](docs/img/pracownia-kafelki.png)

</div>

---

## Po co powstał

Strażnik Pracowni powstał w prawdziwej szkolnej pracowni: 14 komputerów uczniów, jeden komputer nauczyciela
i wspólna sieć szkoły. Gotowe programy albo kosztowały, albo nie robiły tego, czego potrzeba na lekcji,
albo wymagały serwera i domeny. Ten program działa w zwykłej grupie roboczej i nie potrzebuje internetu.

- **Nauczyciel** uruchamia `StraznikPracowni.exe` i widzi całą salę.
- **Na komputerach uczniów** ten sam plik działa jako mała usługa Windows, czyli **agent**.
  Agent wykonuje polecenia **tylko** z komputera nauczyciela, z którym go sparowano.

## Najważniejsze możliwości

| | |
|---|---|
| 🖥️ **Podgląd sali** | Miniatury ekranów wszystkich uczniów na kafelkach, podgląd na żywo jednego komputera (ze zrzutem i nagrywaniem obrazu do pliku) i przejęcie myszy i klawiatury. |
| 📽️ **Prezentacja** | Ekran albo jedno okno nauczyciela na pełnym ekranie u wszystkich uczniów, z blokadą myszy i klawiatury. Płynnie, w 60 kl./s, przez H.264. |
| 🔒 **Blokady** | Blokada ekranu, blokada stron WWW z listą dozwolonych, całego internetu (Zapora Windows), pamięci USB, tapety, motywu, paska zadań i ustawień ekranu. Działają też po restarcie. |
| 📂 **Pliki** | Wysyłanie materiałów na wszystkie komputery naraz, zbieranie prac od uczniów, menedżer plików nauczyciel ↔ uczeń. |
| ⚡ **Zasilanie i logowanie** | Włączanie sali przez Wake-on-LAN, wyłączanie, restart, wylogowanie i **zdalne zalogowanie** wybranego konta. |
| 🛠️ **Zarządzanie** | Konta, programy (autostart, blokada uruchamiania, instalacja), czyszczenie komputerów przed nowym rokiem szkolnym. |
| 📱 **Pilot w telefonie** | Telefon przełącza slajdy przez własny hotspot komputera. Ma podgląd ekranu i funkcję **„Zamroź widok”**. |

<table>
<tr>
<td><img src="docs/img/prezentacja.png" alt="Okno Prezentacja"></td>
<td><img src="docs/img/pilot-telefon.png" alt="Pilot w telefonie"></td>
</tr>
<tr>
<td align="center"><sub>Wybór ekranu do prezentacji</sub></td>
<td align="center"><sub>Pilot w telefonie – zwykły i zamrożony widok</sub></td>
</tr>
</table>

## Dokumentacja

- 📘 **[Przewodnik dla nauczyciela](docs/PRZEWODNIK.md)** – prostym językiem, krok po kroku, ze zrzutami ekranu.
- 🔧 **[Dokumentacja techniczna](docs/TECHNICZNA.md)** – architektura, protokół, bezpieczeństwo, budowanie ze źródeł.

## Szybki start

1. Pobierz `StraznikPracowni.exe` z [najnowszego wydania](https://github.com/KulawiakCKZiU/StraznikPracowni/releases/latest) (albo z folderu [`Gotowy`](Gotowy)).
2. Uruchom go na **komputerze nauczyciela**. Program poprosi o uprawnienia administratora.
3. Otwórz **Pracownia → Instalator agenta**, włącz „Link w sieci szkolnej” i skopiuj polecenie.
4. Na każdym komputerze ucznia wklej to polecenie w oknie **Win + R** i kliknij **Zainstaluj agenta**.
5. Wróć do konsoli i kliknij **Odśwież**. Komputery pojawią się na liście.

Szczegóły i inne sposoby instalacji, np. z pendrive'a, opisuje [przewodnik](docs/PRZEWODNIK.md#2-pierwsze-uruchomienie).

## Wymagania

- Windows 10 lub 11 (64-bit) na komputerze nauczyciela i na komputerach uczniów.
- Konto administratora do instalacji. Uczniowie powinni pracować na **kontach standardowych**.
- Wszystkie komputery w jednej sieci lokalnej, kablowej lub Wi-Fi. Domena nie jest potrzebna.
- Opcjonalnie: Wake-on-LAN włączony w BIOS/UEFI, karta Wi-Fi z obsługą hotspotu (do pilota).

## Technologie w skrócie

C# / WPF (.NET Framework 4.8) · natywne moduły C++ (DXGI Desktop Duplication, Windows.Graphics.Capture,
Media Foundation H.264, Direct3D 11, Direct2D) · własny Credential Provider (C++/COM) · TLS 1.2 z wzajemnym
uwierzytelnieniem certyfikatami · DPAPI · zasady przeglądarek, lokalne zasady grupy · WinRT (hotspot) ·
własny koder QR. Całość to **jeden plik exe** bez zewnętrznych zależności.

## Jak powstał

Strażnik Pracowni jest projektem **„vibecodowanym”** – kod napisała sztuczna inteligencja
[Claude Code](https://claude.com/claude-code) (Anthropic) na podstawie rozmów z autorem. Autor wymyślał funkcje,
opisywał, jak program ma działać na lekcji, testował każdą wersję w prawdziwej pracowni i zgłaszał poprawki,
a Claude Code projektował rozwiązania, pisał i poprawiał kod (C#, C++) oraz tę dokumentację.
Założenia projektu (podział ról, architektura, bezpieczeństwo) opisuje [docs/PLAN.md](docs/PLAN.md).

## Autor

**Rafał Kulawiak** – nauczyciel informatyki. Program powstał na potrzeby własnej pracowni
i jest rozwijany na podstawie codziennej pracy na lekcjach.

## Licencja

Projekt udostępniony na licencji [MIT](LICENSE) – możesz go swobodnie używać, modyfikować
i rozpowszechniać, także w innych szkołach, pod warunkiem zachowania informacji o autorze i licencji.
