# DupeFinder

Program na Windows, który znajduje duplikaty plików (głównie filmów) i przenosi zbędne kopie do Kosza. Listę plików bierze z bazy programu [Everything](https://www.voidtools.com/), więc nie musi sam skanować dysków.

## Co robi

- Szuka plików o tym samym rozmiarze, domyślnie też o tej samej nazwie (także z dopiskiem „(1)” lub „kopia”).
- Sprawdza kopie szybko po fragmentach albo dokładnie, porównując całą zawartość (SHA-256).
- Porównuje całe foldery z miniaturami.
- Oznacza pliki i foldery jako „Nie ruszaj”, żeby nie dało się ich usunąć.
- W każdej grupie zawsze zostawia co najmniej jedną kopię.
- Zapisuje i wczytuje listę duplikatów w CSV.

## Wymagania

- Windows z .NET Framework 4.8
- Everything z włączonym indeksowaniem rozmiaru plików (Opcje > Indeksy)

## Budowanie

Potrzebne jest .NET SDK:

```
dotnet build kod -c Release
```

Gotowy program: `kod/bin/Release/net48/DupeFinder.exe`.

## Raport bez okna

```
DupeFinder.exe --raport raport.txt
```

Szuka kopii wideo i zapisuje wynik do pliku. Niczego nie usuwa.

## Foldery

- `kod/`: kod programu
- `test/`: pomocniczy pomiar szybkiego porównywania filmów

Swoje dane (listę, wyniki porównań, miniatury, chronione pliki) program trzyma w `%LOCALAPPDATA%\DupeFinder`.
