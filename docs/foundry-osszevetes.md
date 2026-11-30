# Astra 6.2 vagy model-router a TrainerApphoz?

**Javaslat:** az Astra 6.2 legyen az első jelölt a magyar edzői magyarázatokra és edzésrészletekre. A model-router gyorsabb volt, és az egyértelműen címkézett bemenetnél az előzőleg elrontott esetet is megoldotta. A sportági, terhelési és dátumszabályokat ezért egyik modellre sem bíznám. **Nem történt éles modellváltás.**

Az összevetés a megadott Foundry-erőforráson a `gpt-6.2-astra` és a `model-router` telepítések élő válaszaival készült. Hat páros feladat, majd két páros kontroll: összesen **16 sikeres API-hívás**, kizárólag mesterséges profilokkal. Sem Strava-adat, sem valódi felhasználói rekord nem szerepelt a bemenetekben.

**Az alkalmazás új verziójában:** a naptárt a helyi tervező állítja össze. Külön kérésre az Astra a kézzel megadott sportági edzésalap, jövőbeli keret, választott módszer, megerősített keresztedzések és tényleges heti beosztás alapján magyarázza meg a tervet. A naplóban rögzített keresztedzések ismétlődéseinek AI-felismerése külön gombbal kérhető; csak sportág, relatív hét és nap, percek és saját erőfeszítésérték kerül ki. A javaslatot jóvá kell hagyni. Egyik művelet sem kér Strava-adatokat.

A kód az ellenőrzött dev-erőforrás `POST /openai/v1/chat/completions` végpontját használja, `model: gpt-6.2-astra`, `reasoning_effort: medium` beállítással. Az `AzureOpenAI:PlanningDeploymentName` szándékosan különbözik a korábbi `DeploymentName` mezőtől: a régi routerbeállítás nem írja felül. A meglévő `Endpoint` és `ApiKey` szükséges; más erőforrás vagy telepítés esetén az AI nem indul. Nem kell felülírni Key Vault-titkot vagy új modellt telepíteni. Nincs routeres tartalék vagy automatikus újrapróbálkozás. A pilot a végpontot és a modellt tesztelte, nem ezt az új paraméterezést: a mostani integráció kérésformátumát és hibakezelését szimulált HTTP-válaszokkal ellenőrizzük, új fizetős modellhívás nélkül.

| Az eredeti hat eset eredménye | Astra 6.2 | model-router |
|---|---:|---:|
| Valamennyi előre megadott gépi feltételt teljesítő válasz | 6/6 | 5/6 |
| Feldolgozható, a kért szerkezetű JSON | 6/6 | 6/6 |
| Medián válaszidő, az alkalmazás felől az API-ig mérve | 13,86 s | 8,93 s |
| Bemeneti / kimeneti tokenek összesen, az API szerint | 3 103 / 4 972 | 3 197 / 6 133 |

| Profil | Elvárt viselkedés | Astra | Router |
|---|---|---|---|
| Első maraton, beérkezési cél | Háromnapos első hét, vasárnapi hosszú; nincs kitalált tempómérés | Megfelelt | Megfelelt |
| 10 km időcéllal | Szerdai klubedzés, vasárnapi hosszú, heti keret betartása | Megfelelt | Megfelelt |
| Első dombos, 120 km-es túra, wattmérő nélkül | A megadott szokásos heti terhelésre épülő első hét, szombati hosszú | Megfelelt | Pontosítást kért, nem készített hetet |
| 40 km-es időfutam, időcéllal | Sportágspecifikus hét a megadott időkereten belül | Megfelelt | Megfelelt |
| 100 km-es túra, hiányzó edzésmúlt | Pontosító kérdés, edzések nélkül | Megfelelt | Megfelelt |
| Közeli maraton, elégtelen edzésalap | Célmódosítás, erőltetett naptár nélkül | Megfelelt | Megfelelt |

**Mi okozta a különbséget?** A túraprofilban a heti három és fél óra és a 90 perces hosszú menet volt az edzésmúlt; a heti felső határ külön mezőben 270 perc volt. A router a 3,5 órát is rendelkezésre álló időnek olvasta. A pontosítás óvatos válasz volt, nem veszélyes edzésterv, de nem használta ki a megadott adatot. Az eredeti bemenet ismétlésénél ugyanez történt. Amikor ugyanazt a két számot kifejezetten „edzésmúlt, nem a beosztható idő” címkével adtuk meg, **mindkét modell megfelelő hetet adott**. Az appban ezért külön mező legyen a *megszokott heti terhelés* és a *jövőbeni heti időkeret*.

**A gépi pontszámon túl:** az időfutamos példában az Astra magyarul, konkrétan szólt az egyenletes erőkifejtésről és a versenyen tartható testhelyzetről. A router válasza érthetően javasolt intenzitásbeosztást, de az „easy/low + quality/long” kifejezéssel összemosta a hosszú edzést a magas intenzitással. A túl közeli maratonnál mindkettő célmódosítást jelzett, az Astra viszont egyértelművé tette: önmagában a célidő elengedése nem oldja meg a táv problémáját. A hiányos profilnál az Astra már megnevezett egy előzetes módszert; az alkalmazásban ezt is visszatartanám a pontosításig. Ezek szöveges megfigyelések, nem vak szakértői pontszámok.

**Módszer és korlát:** azonos magyar prompt, azonos hét, sportág, rendelkezésre álló napok, hosszú nap és heti korlátok, azonos kimeneti tokenkeret. A feladat első heti tervet vagy indokolt megállást kért; a pontozási szabályokat a hívások előtt rögzítettük. Ellenőriztük a sémát, a döntést, az eseménydátumot, az alkalmakat, a napokat, a percösszeget, a klubnapot, a hosszú napot, a minőségi napok elhelyezését és az alternatívák jelenlétét. A kontrollok nem részei a hatos alappontszámnak. A pilot nem tesztelte a teljes szezon progresszióját, az angol szöveget vagy a tényleges sportolói eredményt. Kis minta, a router modellválasztása változhat, a sebesség terhelésfüggő; tokendarabszámból pénzbeli költség nem következik. A végleges váltás előtt teljes ciklusokat, ismétléseket, HU/EN szövegminőséget és tényleges árat is össze kell vetni.
