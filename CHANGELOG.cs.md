# Seznam změn

Co se změnilo v každé verzi NKS Task Manageru, psáno pro ty, kdo ho používají. English: [CHANGELOG.md](CHANGELOG.md).

Data jsou data vydání. Každá verze je na [stránce vydání](https://github.com/nks-hub/nks-taskmgr/releases) s podepsaným instalátorem.

## 0.2.32 (23. 12. 2026)

### Opraveno

- Okno Spuštěné a ukončené procesy zůstává otevřené, i když hlavní okno minimalizujete nebo schováte k hodinám. „Zobrazit v Procesech“ pak proces vybralo v okně, které nebylo vidět, a „Spustit jako správce“ tam otevřelo svůj dotaz. Oba příkazy teď hlavní okno nejdřív vrátí na obrazovku.
- Tlačítko „Spustit jako správce“ se v tomto okně objevilo až při první obnově seznamu. Teď je tam hned po otevření.
- Procesy, které skončily ve stejném okamžiku, si v seznamu mezi obnovami měnily pořadí. Teď ho drží.
- Když proces běžel přes změnu letního času, vyšla jeho doba běhu o hodinu jinak a konec se mohl zařadit před spuštění. Časy si teď nesou posun od UTC, takže doba i pořadí sedí.
- Německý stavový řádek tohoto okna psal, že bez práv správce nejsou vidět procesy, které skončily „asi sekundu po spuštění“. Správně jde o procesy, které skončily do asi jedné sekundy.
- Aplikace mohla při ukončení spadnout, když jste ji zavřeli do sekundy po přepnutí pohledu a seznam mezitím nedostal fokus. Časovače hlavního okna teď po jeho zavření nic nedělají.
- Když stejný stažený balíček mazaly dva úklidy aktualizací naráz, ten pomalejší hlásil „Přístup k položce byl odepřen“. Přístup nikdo neodepřel, soubor se právě mazal. Úklid ho teď hlásí jako chybu souboru.

## 0.2.31 (23. 12. 2026)

### Opraveno

- Když byly všechny procesory vytížené, přestala se načítat zařízení: stavový řádek hlásil „Collector operation timed out“, Výkon ukazoval jen procesor a paměť a grafy měly několikasekundové díry. Pomocné procesy, které data čtou, teď běží s vysokou prioritou jako Správce úloh Windows a na pomocný proces, který startuje pomalu, se počká, místo aby se spouštěl znovu. Vzorek už nečeká na síťové služby Windows, na ovladače nepřipojených síťových rozhraní ani na čítače, které vytížená grafická karta nebo síťový ovladač vracejí pozdě; do příchodu nového údaje ukazuje poslední a to, co opožděný údaj naměřil, se započítá do dalšího. Naměřená čísla jsou v [docs/performance.md](docs/performance.md).
- Stavový řádek hlásil nepovedené čtení anglickým textem chyby. Teď v jazyce aplikace napíše, že se nepodařilo načíst procesy, zařízení nebo služby a jestli to zkouší znovu; původní text je v bublině. Hlášení je vidět ve všech zobrazeních a totéž píše prázdný seznam služeb.
- Server MCP posílal popis vytáčeného připojení, tedy název, který mu dal uživatel, a u připojení VPN ho mohl poslat ve chvíli, než ho Windows jako VPN ohlásily. Popis tunelového nebo PPP rozhraní se teď neposílá nikdy.

### Změněno

- Další vzorek se bere jeden interval po vyžádání předchozího, takže doba čtení už interval neprodlužuje. Jen po vzorku, který trval déle než čtvrtinu intervalu, přijde další tři čtvrtiny intervalu po jeho doručení.
- Na vytíženém počítači může síťovému adaptéru chvíli chybět název sítě a adresy. Připojení VPN se označí, jakmile ho Windows ohlásí: síťové služby se dotazují, když se rozhraní objeví nebo připojí, a jinak každých pět sekund.

## 0.2.30 (14. 12. 2026)

### Nové

- Přístup pro AI klienty: `nks-taskmgr-mcp.exe` vedle aplikace odpovídá protokolem MCP na devět dotazů, které jen čtou: zatížení, procesy, jeden proces, služby, položky po spuštění, hardware, zaznamenaná historie a využití aplikací. Je vypnutý, dokud ho nezapnete v Nastavení, Oprávnění, a přepínač platí okamžitě. Příkazové řádky, jména účtů, adresy, spojení, sériová čísla a názvy oken se neposílají nikdy. Jak připojit klienta, je v [docs/mcp.md](docs/mcp.md).

### Změněno

- Rychlý přehled má jeden zaoblený rámeček a údaj bez hodnoty je pomlčka.
- Bublina „Hledat (Ctrl+F)“ už při psaní nezůstává nad oknem, zkratku ukazuje samo pole.

### Rychlejší

- Řazení tabulky procesů: první změněný obraz za 153 ms místo 185 ms, měřeno ve virtuálním stroji ([docs/performance.md](docs/performance.md)).

## 0.2.29 (14. 12. 2026)

### Nové

- Výkon, grafická karta: otáčky ventilátoru, příkon v procentech limitu karty, takt jádra a paměti, pokud je ovladač hlásí. Výkon, procesor: příkon, pokud ho Windows měří. Hodnota, kterou hardware nenabízí, nezabírá řádek.
- Baterie notebooku: vlastní stránka s nabitím, stavem, výkonem nabíjení nebo vybíjení, zbývajícím časem, opotřebením a kapacitami. Počítač bez baterie o ní nic neukazuje.
- Procesory s výkonnými a úspornými jádry je v grafech a v dialozích spřažení a CPU Sets označují P a E.
- Historie uchovává příkon procesoru, grafických karet a baterií.
- Procesy: v „Běh a priorita“ jde nastavit priorita vstupu a výstupu a priorita paměti, obě jdou zobrazit i jako sloupce.
- „Ladit…“ spustí ladicí program zaregistrovaný ve Windows, pokud tam nějaký je.
- Služby a Po spuštění: položku jde smazat. Všechno, co k ní patří, se předtím uloží do zálohy a „Obnovit smazané…“ ji vrátí. Služby a ovladače samotných Windows aplikace smazat odmítne. Položka po spuštění, jejíž program už neexistuje, to řekne.
- Nastavení jde exportovat do souboru a zase načíst; předem je vidět, co se změní, a současné nastavení zůstane uložené.
- Prahy pro procesor, paměť, disk, grafickou kartu a její teplotu obarví ikonu v oznamovací oblasti; oznámení Windows je volitelné.
- „Rychlý přehled“ v nabídce ikony: čtyři údaje s poslední minutou a tři nejvytíženější procesy.
- Souhrnné okno může zůstat na ploše jako monitor: neprůhlednost, zamčená poloha, klepnutí skrz okno.

### Změněno

- Výkon: procesy pod grafem patří k času, na který do něj kliknete, ne k současnosti; řádek nad nimi říká údaj a čas a křížek vrátí současný stav. Jsou hned pod grafem, mají své ikony a jejich nadpis otevře Procesy seřazené podle téhož údaje.
- Výkon: stránka každého zařízení se ve výchozím okně vejde bez posouvání; grafy ustoupí údajům, nebo využijí volné místo.
- Výkon, grafická karta: tři procesy, které drží nejvíc její paměti.
- Historie se otevře na údaji grafu, ze kterého přicházíte, jde v ní hledat a nabízí i paměť grafických karet a čtení a zápis disků.
- Služby: jeden řádek na službu a seznam má celou stránku, dokud nějakou nevyberete. Odkaz na proces služby funguje i bez práv správce.
- Skok na proces vypne jen ten filtr, který ho skrývá; prázdné hledání řekne, který filtr skrývá zbytek.
- Z procesu se dostanete na jeho položku po spuštění a zpět, ze spojení na službu, ze služby klávesou Enter na proces.
- Delete na aplikaci ukončí celou, jak říká její řádek; u spojení, které zavřít nejde, řekne proč.
- Pravidlo vytvořené z procesu na něj platí hned a pravidla jdou upravit.
- Porovnání snímků nabídne poslední dva uložené, jedním z nich může být současný stav; první jsou nové a ukončené procesy, pak největší změny.
- Ctrl+C kopíruje v každém seznamu, hledání objektů jde ovládat klávesnicí, CSV uloží i Aplikace a Uživatele.
- „Zkopírovat hlášení“ v nastavení dá do schránky verzi a poslední chyby bez cest z profilu, účtů a příkazových řádků.

### Opraveno

- Zaškrtnutí prahu nereagovalo na čtečku obrazovky.
- Bublina v nízkém grafu se u pravého okraje uřízla.
- Výkon se na vytíženém počítači otevřel na disku místo na procesoru.
- V angličtině měly kapacita a odezva disku a další měřené hodnoty desetinnou čárku.

### Rychlejší

- Okno ukáže změřené hodnoty pár milisekund po změření. Dosud čekalo na své další kolo, až čtvrt sekundy.

## 0.2.28 (14. 12. 2026)

### Nové

- Hledání v Procesech a Aplikacích najde program i podle cesty, podle služeb, které v něm běží, a podle názvů jeho oken; bublina u názvu řekne, podle čeho se našel. Číslo dál hledá PID.
- Procesy: „Bez systémových“ vynechá procesy samotných Windows. Stavový řádek říká, kolik jich je skrytých, součty v záhlaví zůstávají za celý počítač.
- „Najít proces podle okna“ v nabídce hledání objektů: kliknete na okno a vybere se jeho proces.
- Aplikace: aplikaci s více okny jde rozbalit na jednotlivá okna a na každé se přepnout, minimalizovat ho, maximalizovat nebo požádat o zavření.
- „Exportovat zobrazené jako CSV…“ (Ctrl+Shift+E) uloží zobrazenou tabulku v Procesech, Službách, Spojeních, Po spuštění a na obou stránkách Historie, s oddělovačem a formátem čísel podle nastavení Windows.
- Nastavení: velikosti ve dvojkových (MiB, GiB) nebo desítkových (MB, GB) jednotkách, rychlost sítě v bitech nebo bajtech.
- Stažený instalátor vydání, které bylo staženo zpět, se smaže a okno aktualizací to oznámí.

### Opraveno

- Historie: při minimalizovaném okně se procesy zapsaly až do dalších pěti sekund, takže tabulka pod grafem špičku nevysvětlila. Teď patří do doby, ve které se naměřily. Co se zaznamenalo před touto verzí, zůstane posunuté.
- V nejmenším okně jde přehled klávesových zkratek dorolovat až na konec a v Historii je vidět řádek se zdrojem.
- Zavření aplikace s otevřeným dialogem pro výběr souboru končilo chybou.
- Historie: seznam veličin převezme názvy síťových karet a disků, jakmile jsou známé, a po přiblížení na výběr výběr zmizí.

## 0.2.27 (14. 12. 2026)

### Nové

- Historie, stránka Prostředky: zaznamenaná historie na jednom místě. Graf zvolené veličiny, pod ním pruh celého období (1 hodina až 30 dní) s rámečkem, který jde posouvat a roztahovat, a procesy vybraného okamžiku nebo úseku. Úsek vyberete tažením v grafu, „Přiblížit na výběr“ zúží zobrazení na něj a řádek nad grafem řekne jeho průměr a maximum. Třetí volba vypíše procesy, které se v něm spustily a skončily. Nahrazuje samostatné okno „Procesy v čase“.

### Změněno

- Nabídka procesu má nahoře jen ukončení, podrobnosti a umístění souboru; běh a priorita, prozkoumání a kopírování jsou v podnabídkách. Stejně se zkrátily nabídky ve Výkonu.
- Spojení a porty: jedna řada filtrů (Vše, Naslouchá, Připojeno, UDP), hledaný port nebo text je zvýrazněný, řádek bez vzdáleného konce ukazuje pomlčku a nabídka řádku rovnou nabízí zavření spojení, ukončení procesu a kopírování obou adres.

## 0.2.26 (14. 12. 2026)

### Nové

- Spojení a porty: devátý pohled (Ctrl+9) vypíše spojení TCP a naslouchající porty TCP a UDP s procesem, kterému patří, se službami za sdíleným hostitelem, oběma adresami a porty a se stavem. Filtry podle protokolu, rodiny adres a stavu, hledání portu, adresy nebo procesu a „Přejít na proces“. Spojení TCP přes IPv4 jde po potvrzení zavřít; vyžaduje to práva správce.
- Kdo drží soubor: stačí přetáhnout soubor nebo složku do okna, nebo použít „Najít, co používá soubor…“ v hledání objektů. Nejdřív se zeptá Restart Manageru Windows, pak prohledá otevřené handly všech procesů. U každého procesu je vidět, jak soubor drží (Restart Manager, handle, pracovní složka, stejný soubor pod jiným názvem), a jde ho zobrazit v Procesech, ukončit nebo mu daný handle zavřít. Hledání, které nemohlo přečíst všechny procesy, řekne, co mu uniklo, místo „nic to nepoužívá“.
- Pravidla pro procesy: „Vytvořit pravidlo pro tento program…“ v nabídce procesu nebo Nastavení, oddíl Pravidla. Pravidlo určuje program názvem souboru, volitelně celou cestou a vydavatelem podpisu, a jednou nastaví prioritu, režim efektivity, spřažení nebo CPU Sets každému procesu programu, který se spustí po něm. „Použít teď“ dosáhne i na procesy, které už běží, a u každého pravidla je vidět, kolikrát se použilo, bylo odmítnuto nebo selhalo.
- Hlášení úniků: proces, kterému aspoň deset minut přibývají handly, soukromá paměť, vlákna nebo objekty GDI a USER, proces s více než 100 000 handly, rodič, který hromadí podřízené procesy, a nečinné procesy bez rodiče dostanou značku u názvu; popisek říká, co roste, z kolika na kolik. „Nehlásit tento program“ v nabídce a přepínač v Nastavení hlášení vypnou.

## 0.2.25 (14. 12. 2026)

### Nové

- Historie na disku: aplikace za běhu každých 5 sekund zaznamenává prostředky a nejvytíženější procesy. Grafy ve Výkonu mají nově rozsahy 3 hodiny, 24 hodin a 7 dní a ukazují i to, co se zaznamenalo při dřívějších spuštěních. Úsek bez dat zůstává prázdný a odečet říká proč: aplikace neběžela, počítač spal nebo byl záznam pozastavený.
- „Procesy v čase…“ vypíše procesy připnutého okamžiku nebo vybraného úseku z historie na disku, když už je paměť nedrží, a řekne, který zdroj ukazuje.
- Nastavení, oddíl Historie: záznam jde vypnout, zvolit, jak dlouho se uchovává (výchozí 30 dní) a kolik místa smí zabrat (výchozí 2 GiB), a smazat ho. Zaznamenaná historie obsahuje názvy procesů a zůstává ve vašem profilu na tomto počítači.

## 0.2.24 (14. 12. 2026)

### Nové

- Běh na pozadí: „Spustit po přihlášení“ v Nastavení spustí aplikaci skrytě, jen s ikonou u hodin, a „Zavřít do oznamovací oblasti“ změní zavírací tlačítko tak, že okno jen skryje. Globální zkratka podle vlastního výběru zobrazí okno z kteréhokoli programu a znovu ho skryje.
- Procesy na Windows 11 24H2 a novějších: čtení a zápis na disk a síťový provoz každého procesu, i systémového, se berou ze seznamu procesů Windows a nepotřebují práva správce. Popisky záhlaví říkají, který zdroj právě platí. Starší Windows zůstávají u dosavadních zdrojů.
- Procesy: volitelný sloupec „Přepnutí kontextu/s“. Čísla ukazuje na Windows 11 24H2 a novějších.
- Disky: zdraví a teplota se nečtou z uspaného disku, z pevného disku, který od posledního čtení nic nedělal, z disků přes USB a na řadičích s jiným ovladačem než stornvme, storahci a atapi. Dva přepínače v Nastavení, oddíl Zařízení, čtení vypnou nebo povolí i jiné řadiče. Když dotaz na zdraví zamrzne nebo při něm počítač spadne, zůstane čtení vypnuté, dokud ho znovu nezapnete.
- Grafika: teplota uspaného grafického adaptéru se nečte, takže ho dotaz nebudí.
- Po deseti minutách skrytí nebo minimalizace aplikace uvolní uložené ikony a kresby grafů.
- Instalátor i odinstalace nejdřív zavřou běžící kopii a odinstalace zruší spuštění po přihlášení.

## 0.2.23 (13. 12. 2026)

### Nové

- Procesy: sloupec Proces ukazuje popis programu a za ním jméno souboru, například „Průzkumník Windows  explorer.exe“. Hledání i řazení pracují s obojím. Kdo chce jen jména souborů, vypne „Název jako popis a soubor“ v nabídce Sloupce nebo v Nastavení.
- Procesy: volitelný postranní panel vybraného procesu s rodičem, časem spuštění, uživatelem, úrovní integrity, příkazovým řádkem, křivkami CPU a paměti a akcemi Ukončit a Podrobnosti. Výchozí je vypnutý, zapíná se v Nastavení nebo v nabídce Sloupce. V okně užším než 900 px se skryje.
- Tabulky: nuly a hodnoty, které nejdou změřit, jsou v Procesech, Aplikacích a Uživatelích šedé, takže vyniknou řádky, kde se něco děje. Vysoký kontrast nechává systémové barvy.
- Hledání: když hledání filtruje tabulku, má pole barevný rámeček a stavový řádek ukazuje „N z M“. Prázdné pole ukazuje Ctrl+F a v každém pohledu říká, co prohledává.
- Procesy: když ukazatel myši drží pořadí seznamu, je u seřazeného záhlaví místo šipky značka pauzy.
- Procesy: dvojklik na okraj záhlaví sloupce přizpůsobí šířku obsahu, stejný příkaz je v nabídce záhlaví. Pravým tlačítkem na buňku jde zkopírovat jen ta buňka.
- Po spuštění: přepínač zapnutí přímo v řádku, hledání podle názvu, vydavatele, příkazu nebo poznámky a počet povolených položek.
- Služby a Po spuštění: řádek jde připnout nahoru a dát mu krátkou poznámku. Poznámky se prohledávají a zůstávají i po zavření.
- Výkon: zařízení jde skrýt a přeřadit tažením, klávesami Alt+↑ a Alt+↓ nebo z nabídky dlaždice. „Obnovit výchozí zobrazení a pořadí“ vrátí výchozí seznam.
- Nastavení: všechna nastavení na jedné stránce s hledáním, otevírá se Ctrl+čárkou nebo z nabídky ozubeného kola. Změněná volba má tlačítko, které vrátí výchozí hodnotu.
- Stavový řádek: odznak ukazuje, jestli aplikace běží jako běžný uživatel, nebo jako správce; běžnému uživateli nabídne spuštění jako správce.
- Cesty, příkazové řádky a adresy mají neproporcionální písmo v tabulce procesů, v podrobnostech procesu a v Po spuštění.

### Opravy

- Světlý motiv: vedlejší text je tmavší, takže zůstává čitelný i na vybraném řádku a pod ukazatelem myši.

## 0.2.22 (9. 12. 2026)

### Opravy

- Procesy: při velkém provozu disku, od tisíců operací za sekundu, už zápisy na disk a síť u procesů nespadnou všem najednou do neznáma. Bez přiřazení zůstanou jen operace, které se nevešly do zpracování.

## 0.2.21 (9. 12. 2026)

### Nové

- Sestava: úplný přehled počítače po oddílech Systém, Procesor, Paměť, Základní deska a firmware, Úložiště, Grafika, Síť a UPS. Každý disk, grafická karta a síťový adaptér má vlastní blok. V širokém okně jsou oddíly ve dvou sloupcích. Zkopírovat jde celá sestava i jeden oddíl.
- Uživatelé: připojení k relaci jiného uživatele po zadání jeho hesla, přepnutí uživatelského účtu a obrázek účtu u jména. Odpojit, Odhlásit a Odeslat zprávu fungují i pro víc vybraných relací najednou.

### Opravy

- Procesy: když je myš nad seznamem a pořadí se přidrží, ukončený proces už nemá „Ukončeno“ v každém sloupci, slovo zůstane jen u názvu. Počet procesů ukazuje jen běžící a zvlášť dopíše, kolik ukončených zmizí, až myš ze seznamu odjede.
- Procesy: program bez vlastní ikony má obrys okna jako ve Správci úloh Windows, ne ikonu dokumentu.
- Po spuštění: naplánovaná úloha OneDrivu se jmenuje „OneDrive Startup Task“, bez dlouhého identifikátoru účtu za názvem.
- Grafy: hodnota, kterou se nepodařilo změřit, se ukáže jako mezera a nemůže shodit vykreslení grafu.

## 0.2.20 (9. 12. 2026)

### Nové

- Procesy: záhlaví sloupců ukazuje nad názvem součet za celý počítač (CPU 16 %, paměť 44 %, propustnost disků a sítě, GPU).
- Procesy: buňky se podbarvují podle toho, jak je hodnota vysoká, ve čtyřech stupních. Vypnete to v nabídce Sloupce → Barevné odstupňování hodnot.
- Procesy: paměť, disk a síť umí místo hodnot ukazovat procenta (Sloupce → Hodnoty prostředků). U paměti je to podíl fyzické paměti, u disku a sítě podíl na součtu všech procesů v danou chvíli.
- Procesy: volitelné sloupce GPU engine (například „GPU 0 - 3D“), Vyhrazená paměť GPU a Sdílená paměť GPU.
- Procesy: volitelné sloupce Spotřeba energie a Trend spotřeby energie s pěti úrovněmi od velmi nízké po velmi vysokou. Úroveň je náš odhad z vytížení procesoru, disku a GPU. Vzorec Správce úloh Windows není zveřejněný, takže se hodnoty můžou lišit.

### Opravy

- Nečinný proces se už nepodbarvuje jako zátěž.

## 0.2.19 (9. 12. 2026)

### Nové

- Historie aplikací: nový pohled (Ctrl+8) s časem procesoru, sítí a měřenou sítí po aplikacích za posledních 30 dní. Čte stejné záznamy Windows jako Správce úloh a nepotřebuje práva správce. Tlačítko Odstranit historii využití začne nové období, záznamy Windows nemaže.
- Procesy: sloupec Paměť, který ukazuje totéž co Paměť ve Správci úloh (soukromá pracovní sada). Starší sloupec Soukromá paměť (velikost potvrzení) zůstává.
- Procesy: 20 volitelných sloupců z karty Podrobnosti Správce úloh: čas procesoru, čas spuštění, ID relace, špička pracovní sady, výpadky stránek, stránkovaný a nestránkovaný fond, základní priorita, operace čtení, zápisu a ostatní, uživatel, příkazový řádek, cesta, popis, platforma, zvýšená práva, virtualizace UAC, objekty GDI a objekty USER.
- Výkon, paměť: na co se paměť používá (používáno, upraveno, pohotovostní, volné, komprimováno), v číslech i jako proužek.
- Výkon, disk: typ (SSD nebo HDD), formátovaná kapacita, jestli jde o systémový disk a jestli je na něm stránkovací soubor.
- Výkon, síť: adresy IPv4 a IPv6, název sítě a u Wi-Fi síla signálu.
- Výkon, GPU: verze a datum ovladače, úroveň DirectX a umístění na sběrnici PCI.
- Oznamovací oblast: ikona ukazuje aktuální vytížení procesoru jako sloupec.
- Po spuštění: volitelné sloupce (typ spouštění, CPU a disk při spuštění, běží nyní, čas zakázání, příkazový řádek). Vyberete je pravým tlačítkem na záhlaví tabulky.
- Nastavení: Výchozí stránka a Minimalizovat při použití (okno se po přepnutí do jiné aplikace minimalizuje).
- Ctrl+Tab a Ctrl+Shift+Tab přepínají mezi pohledy.

### Opravy

- Po spuštění: po návštěvě jiných pohledů chyběly u části řádků ikony.
- Po spuštění: klik na záhlaví sloupce mimo jeho text nedělal nic, řadit šlo jen klikem přímo na text.
- Po spuštění: při mnoha sloupcích se poslední ořízly, tabulka se teď posouvá do stran.
- Podvržená hodnota „čas zakázání“ v registru mohla rozbít pohled Po spuštění.
- Ikona v oznamovací oblasti se mohla po změně měřítka displeje přestat obnovovat.

### Bezpečnost

- Popis souboru se čte jen z místního disku, nikdy ze síťové cesty převzaté z procesu jiného účtu.
- Čtení Historie aplikací každý záznam před použitím zkontroluje. Na nečekané verzi Windows tak skončí hláškou, ne pádem.

## 0.2.18 (9. 12. 2026)

### Nové

- Procesy a Aplikace: sloupec GPU s nejvytíženějším GPU enginem každého procesu.
- Výkon, procesor: doba provozu a celkový počet popisovačů.
- Sestava: edice Windows, verze, sestavení, architektura, název počítače, datum instalace a poslední spuštění.
- Aplikace: počet aplikací a procesů nad seznamem.
- Po spuštění: v úzkém okně se schová panel podrobností, aby zůstaly vidět sloupce Stav a Dopad.

### Opravy

- Režim efektivity jde zase vypnout a vrátí řízení Windows.
- Změna intervalu obnovy už nenechá v grafech špičku.
- Po spuštění ukazuje jen naplánované úlohy, které se spouštějí přihlášenému uživateli.
- Dva dialogy otevřené ve stejnou chvíli už nezpůsobí chybu.
- Psaní do hledání obnoví seznam hned, i při intervalu 5 s.
- Čtečka obrazovky čte u řádků procesů i jejich stav; opravili jsme několik překladů.

### Bezpečnost

Týká se běhu s právy správce, což je běžný stav, když aplikace nahrazuje Správce úloh.

- Nástroje Windows (Služby, Sledování prostředků) se spouštějí plnou systémovou cestou, takže je program bez práv nepřesměruje jinam.
- Spustit novou úlohu jako správce začíná v systémové složce, takže nespustí soubor podstrčený do vašeho profilu.
- Běžný program už nedokáže zabránit spuštění kopie správce.
- Nastavení, záznam pádů a stažené aktualizace se zapisují tak, že je nejde přesměrovat jinam na disku.
- Akce se souborem u položek Po spuštění a u procesů (ikona, vlastnosti, otevření umístění) ignorují síťové cesty i odkazy, které na ně vedou.

### Rychlost

- Tabulky se přestavují a texty přepisují méně často, když se nic nemění; kontrola režimu efektivity si drží popisovače mezi obnovami.

## 0.2.17 (8. 12. 2026)

### Nové

- Aplikace: Přepnout na přenese okno aplikace do popředí.
- Procesy: Analyzovat řetězec čekání ukáže, na který proces zaseknutá aplikace čeká.
- Procesy v režimu efektivity jsou v seznamu označené.
- Výkon, procesor: volitelný čas jádra v grafu (čárkovaná čára).
- Po spuštění: poslední čas BIOS a údaj, jestli položka právě běží; dále vlastnosti souboru a hledání položky na webu.
- Z pohledu Výkon jde otevřít Sledování prostředků.

### Opravy

- Barvy tlačítek při najetí a stisku odpovídají paletě aplikace ve světlém i tmavém vzhledu.

## 0.2.16 (8. 12. 2026)

### Nové

- Po spuštění: pohled nově ukazuje i úlohy při přihlášení z Plánovače úloh a spouštěcí úlohy aplikací ze Storu a k položkám dopad na spuštění, jak ho změřil Windows. Úlohy a aplikace ze Storu se zapínají a vypínají stejně jako ve Windows, nic se nemaže.
- Klávesnice: Ctrl+1 až Ctrl+7 přepínají pohledy, Delete ukončí vybraný proces, Enter otevře podrobnosti, Ctrl+C zkopíruje vybrané řádky, Esc smaže hledání, Ctrl+N spustí novou úlohu, Ctrl+P pozastaví obnovu, F1 vypíše zkratky a psaním skočíte na řádek.
- Aplikace si mezi spuštěními pamatuje polohu a velikost okna, pohled, řazení a rozložení sloupců.
- Dialog Spustit novou úlohu, volitelně s právy správce.
- Procesy: volitelné sloupce Vlákna a Popisovače; pozastavené procesy jsou označené.
- Režim efektivity pro proces jako ve Správci úloh.
- Intervaly obnovy 2 s a 5 s vedle 250 ms a 1 s.
- Služby: změna typu spouštění (automaticky, opožděně, ručně, zakázáno).
- Vždy navrchu, souhrnné zobrazení a ikona v oznamovací oblasti s volbou schovat okno při minimalizaci.
- Restart Průzkumníka Windows z nabídky procesu.

### Opravy

- Pád při zavírání okna.

## 0.2.15 (17. 11. 2026)

- Údržbové vydání bez viditelných změn.

## 0.2.14 (17. 11. 2026)

### Nové

- Výkon: seznamy „procesy podle sítě“ a „procesy podle disku“ ukazují jen procesy, které používají vybraný adaptér nebo disk.

## 0.2.13 (16. 11. 2026)

### Opravy

- Síť po procesech funguje i na sestaveních Windows, která číslují procesy jinak.

## 0.2.12 (16. 11. 2026)

### Nové

- Síť po procesech funguje bez práv správce.
- Volba Spouštět vždy jako správce pro ty, kdo chtějí i údaje, které Windows dává jen správci.

### Opravy

- Popisky os grafů se už neořezávají; aktivní čas disku vysvětluje popisek.

## 0.2.11 (16. 11. 2026)

### Nové

- Časová osa spuštěných a ukončených procesů s rodičem, příkazovým řádkem, dobou běhu a opakovanými starty.
- Síť po procesech jako vlastní sloupec, oddělený od diskového I/O, ve všech pohledech i v historii.
- Podrobnosti procesu: dlaždice I/O a Síť.
- Aplikace jsou první položkou navigace, Procesy druhou.

### Opravy

- Opakované spouštění se pozná, i když běží víc kopií najednou.
- Po pádu se uklidí zbylé relace sledování.

## 0.2.10 (15. 11. 2026)

### Nové

- Tažením v kterémkoli grafu vyberete časový úsek a uvidíte souhrn procesů a systému za tento úsek.

### Opravy

- Korektura textů ve všech pěti jazycích.

## 0.2.9 (9. 11. 2026)

- Údržbové vydání bez viditelných změn.

## 0.2.8 (9. 11. 2026)

### Nové

- Aktualizace z GitHubu: aplikace zjistí novou verzi, stáhne podepsaný instalátor a nainstaluje ho, i když je nainstalovaná v Program Files.

## 0.2.7 (9. 11. 2026)

### Opravy

- Aplikace a Uživatelé už neblikají, když procesy začínají a končí.
- Počet slotů paměti se v ostatních jazycích zobrazuje bez českého slova navíc.

## 0.2.6 (8. 11. 2026)

### Opravy

- Strom procesů v Aplikacích při obnově neposkakuje.
- Stránka disku ukazuje své procesy a hodnoty SMART v mřížce.

## 0.2.5 (7. 11. 2026)

### Opravy

- Pád při spuštění rovnou do Procesů, Aplikací nebo Uživatelů.

## 0.2.4 (7. 11. 2026)

### Opravy

- Klik na proces ve Výkonu ho vybere v Procesech.
- Dlaždice Výkonu mají zase popis.

## 0.2.3 (7. 11. 2026)

### Vylepšení

- Úspornější pohled Výkon bez opakovaných popisků.

## 0.2.2 (7. 11. 2026)

### Nové

- Nahrazení Správce úloh Windows (Ctrl+Shift+Esc) jde zapnout z každé instalace pro celý počítač; aplikace si o to řekne přes výzvu správce Windows. Původní nastavení jde vrátit.

## 0.2.1 (7. 11. 2026)

### Vylepšení

- Dlaždice Výkonu ukazují rychlost procesoru a krátké hodnoty; výchozí okno je menší.

## 0.2.0 (7. 11. 2026)

### Nové

- Rozhraní je v češtině, angličtině, němčině, slovenštině a polštině. Řídí se jazykem Windows a jde nastavit ručně.

### Opravy

- Hledání objektů už nevzdá proces kvůli popisovačům, které nesmí číst.
- Exportované soubory se pojmenují podle místního času.
- Když pomocný proces skončí předčasně, hláška je ve vašem jazyce.
- Každý minigraf prostředku si drží vlastní měřítko.

## 0.1.0 (6. 11. 2026)

První veřejné vydání.

- Procesy jako tabulka, strom a skupiny aplikací, s hledáním, řazením a rozložením sloupců.
- Podrobnosti procesu: vlákna, moduly, mapa paměti, popisovače a podpisy souborů.
- Akce s procesem: zavřít, ukončit, ukončit strom, pozastavit, obnovit, priorita, afinita, CPU Sets a výpisy paměti.
- Výkon: procesor po logických procesorech, paměť, stránkovací soubor, disky se stavem SMART a NVMe, GPU a síťové adaptéry, s grafy historie.
- Služby: filtry stavu, závislosti, spuštění, zastavení a restart.
- Uživatelé: přihlášené relace se součty prostředků, odpojení, odhlášení a odeslání zprávy.
- Sestava počítače (přehled hardwaru).
- Po spuštění: programy spouštěné po přihlášení z klíčů Run a složek Po spuštění, s podpisem vydavatele; jdou zapnout a vypnout.
- Okno se spuštěními a ukončeními procesů.
- Volitelné nahrazení Správce úloh Windows u podepsané instalace pro celý počítač.
- Aktualizace z místního podepsaného instalátoru.
- Snímky: export do JSON a porovnání dvou snímků.
- Instalátor pro jednoho uživatele nebo pro celý počítač.
