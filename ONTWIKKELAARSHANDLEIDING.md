# Custom Filtering — ontwikkelaarshandleiding

Deze handleiding beschrijft de broncode van versie **4.3.0** van `CCC.CustomFiltering.CompositionApi.Server.Plugin`, gecontroleerd op 28 november 2026. De doelgroep is een ontwikkelaar die de plugin moet begrijpen, onderhouden, debuggen of uitbreiden.

De plugin voegt gebruikersafhankelijke filtergroepen toe aan bestaande leesendpoints van de One Identity Manager 10 Portal API. De configuratie staat in `CCC_CustomFilters` en wordt uitsluitend gelezen via de geauthenticeerde One Identity-sessie van het request. De huidige oplossing combineert `IDynamicFilter` met eigen integratie voor dynamische parameternamen, datamodelmetadata en caching.

Bronverwijzingen in dit document zijn relatief aan de hoofdmap van de repository. Dit document beschrijft de code; het stelt niet vast welke DLL momenteel in IIS geladen is.

## Inhoud

- [1. De centrale vragen](#1-de-centrale-vragen)
- [2. Begrippen en projectindeling](#2-begrippen-en-projectindeling)
- [3. Architectuur en verantwoordelijkheden](#3-architectuur-en-verantwoordelijkheden)
- [4. Opstarten en endpoints voorbereiden](#4-opstarten-en-endpoints-voorbereiden)
- [5. Waar en hoe de configuratie wordt gelezen](#5-waar-en-hoe-de-configuratie-wordt-gelezen)
- [6. De volledige datamodel-flow](#6-de-volledige-datamodel-flow)
- [7. De volledige flow van een filterverzoek](#7-de-volledige-flow-van-een-filterverzoek)
- [8. SQL-clausules en AND/OR](#8-sql-clausules-en-andor)
- [9. De drie cachelagen](#9-de-drie-cachelagen)
- [10. Alle productieclasses en ondersteunende typen](#10-alle-productieclasses-en-ondersteunende-typen)
- [11. Databasecontract en configuratievoorbeelden](#11-databasecontract-en-configuratievoorbeelden)
- [12. Live toevoegen, wijzigen en verwijderen](#12-live-toevoegen-wijzigen-en-verwijderen)
- [13. Logging met NLog](#13-logging-met-nlog)
- [14. Debuggen en foutdiagnose](#14-debuggen-en-foutdiagnose)
- [15. Tests en verificatie](#15-tests-en-verificatie)
- [16. Bouwen en deployment](#16-bouwen-en-deployment)
- [17. Ontwerpkeuzes, beperkingen en upgradepunten](#17-ontwerpkeuzes-beperkingen-en-upgradepunten)
- [18. Wijzigingskaart voor onderhoud](#18-wijzigingskaart-voor-onderhoud)

## 1. De centrale vragen

| Vraag | Antwoord in de huidige implementatie |
| --- | --- |
| Waar begint het? | One Identity roept `CustomFilterProvider.Build(IApiBuilder)` aan bij het opbouwen van het Portal API-project. |
| Wordt daar configuratie gelezen? | Nee. `Build()` registreert alleen een algemene modifier. Er is daar geen ingelogde gebruikerssessie nodig. |
| Waar worden endpoints uitgebreid? | `CustomFilterRegistry.Apply()` voegt een `IClauseProvider`, parametervalidator en routeprovider toe. `CustomFilterRouteProvider.CreateRoutesAsync()` past daarna de concrete GET-routes aan. |
| Waar wordt de configuratie werkelijk gelezen? | In `CustomFilterRepository.LoadAsync(session, endpoint, ct)`, via `session.Source().GetCollectionAsync(...)`. De aanroep bereikt de repository alleen wanneer de configuratiecache moet worden gevuld. |
| Welke sessie wordt gebruikt? | `request.Session`, doorgegeven via de requestcache en sessiecache. De plugin opent geen eigen databaseverbinding. |
| Waar wordt `/datamodel` aangevuld? | De geneste `UserDataModelResponseBuilder` roept eerst de oorspronkelijke objectfactory aan en daarna `CustomFilterEndpoint.AddToDataModelAsync()`. |
| Waar wordt een selectie toegepast? | `CustomFilterEndpoint.GetClausesAsync()` selecteert de filtergroepen. `CustomDynamicFilter.GetClausesAsync()` bouwt per groep een `WhereClause`. One Identity neemt die op in de gegevensquery. |
| Krijgen alle endpoints filters? | Alle geschikte, geauthenticeerde CRUD-leesendpoints krijgen de algemene koppeling. Alleen zichtbare configuratierecords voor het betreffende endpoint leveren filtergroepen op. |
| Kunnen nieuwe filters live worden toegevoegd? | Ja, voor reeds bestaande en voorbereide endpoints. Na het verlopen van de vijfminutencache wordt de configuratie bij het volgende relevante request opnieuw gelezen. |
| Is dit uitsluitend standaard `IDynamicFilter`? | Nee. De instances worden binnen requests gebruikt; ze worden niet in de gedeelde `crud.Read.DynamicFilters`-lijst geregistreerd. |

Aanbevolen eerste leesroute: `CustomFilterProvider` → `CustomFilterRegistry` → `CustomFilterRouteProvider` → `CustomFilterEndpoint` → `CustomFilterRequestCache` → `CustomFilterSessionCache` → `CustomFilterRepository` → `CustomDynamicFilter`.

## 2. Begrippen en projectindeling

Een **filtergroep** is één zichtbaar record uit `CCC_CustomFilters`, met één URL-parameter en nul of meer opties. Een **optie** is één keuze binnen de `CCC_Options`-JSON, met een waarde, een label en een SQL-voorwaarde. Zes opties in één record vormen dus één groep met zes keuzes.

Een **endpoint** is hier de relatieve API-methodenaam, bijvoorbeeld `itshop/requests`. De client kan deze aanroepen als `/portal/itshop/requests`, eventueel voorafgegaan door het basispad van de API Server. In de database staat alleen `itshop/requests`. Het bijbehorende **datamodel** is metadata op `/portal/itshop/requests/datamodel`: onder andere kolommen, beschikbare filters en weergaveconfiguratie. Het is geen lijst met de gefilterde aanvraagrecords.

**OOTB** betekent de standaardfunctionaliteit van One Identity. **Snapshot** betekent de verzameling geparste configuratierecords die voor een sessie/endpoint wordt hergebruikt.

```text
One Identity Custom Filtering/
  CCC.CustomFiltering.CompositionApi.Server.Plugin.csproj
  OneIdentityCustomFiltering.sln
  OneIdentity.References.props
  global.json
  README.md
  ONTWIKKELAARSHANDLEIDING.md
  Properties/PluginAssemblyInfo.cs
  src/                         productiecode, 14 C#-bestanden
  tests/                       consoleprogramma met regressietests
  configuration/
    CustomFilterOptions.json   voorbeeldconfiguratie, geen runtimebron
  database/
    Set-FilterOperator.sql
    Replace-CustomFilterOptions.sql
    backups/                   lokale back-ups; uitgesloten van Git
  bin/ en obj/                 buildoutput
```

De assembly heeft moduleaanduiding `CCC` in `Properties/PluginAssemblyInfo.cs`. `CustomFilterProvider` implementeert `IApiProviderFor<PortalApiProject>` en `IApiProvider`, waardoor de code bij het Portal API-project hoort. De productiecode gebruikt namespace `CCC.CompositionApi.CustomFiltering`.

De JSON- en SQL-bestanden worden niet automatisch door de plugin uitgevoerd of ingelezen. Ook de eventueel aanwezige lege mappen `Custom Filtering` en `Resources` vormen geen configuratiebron.

## 3. Architectuur en verantwoordelijkheden

De architectuur scheidt het opbouwen van gedeelde API-routes van het verwerken van gebruikersafhankelijke gegevens.

```mermaid
flowchart TD
    A[API-project opbouwen] --> B[CustomFilterProvider.Build]
    B --> C[CustomFilterRegistry.Apply]
    C --> D[Algemene handlers op geschikte leesendpoints]
    D --> E[GET endpoint/datamodel]
    D --> F[GET endpoint met custom parameter]
    E --> G[CustomFilterEndpoint]
    F --> G
    G --> H[CustomFilterRequestCache]
    H --> I[CustomFilterSessionCache: vijf minuten]
    I -->|alleen bij vullen of verversen| J[CustomFilterRepository]
    J --> K[request.Session: CCC_CustomFilters]
    G --> L[CustomDynamicFilter]
    L --> M[Opties voor datamodel]
    L --> N[WhereClause voor gegevensquery]
```

One Identity blijft verantwoordelijk voor authenticatie, het leveren van de sessie, de standaardvalidatie, de CRUD-query en de normale toegangscontrole. De plugin bepaalt welke aanvullende filtergroepen de gebruiker kan lezen, welke geselecteerde opties geldig zijn en welke extra voorwaarden aan de query worden toegevoegd.

De globale handlers bevatten geen lijst met filterrecords van een gebruiker. Gebruikersgegevens zitten in afzonderlijke sessiesnapshots en kortlevende requestobjecten. Dit voorkomt dat de gedeelde routeconfiguratie wordt aangepast op basis van de gebruiker die toevallig het laatste request uitvoerde.

## 4. Opstarten en endpoints voorbereiden

### 4.1 Het begin: `CustomFilterProvider.Build()`

Bron: [CustomFilterProvider.cs](src/CustomFilterProvider.cs).

`Build()` maakt één `CustomFilterRegistry` en registreert via `builder.Modify(...)` een modifier voor methoden met een CRUD-model en voor methoden waarvan de URL eindigt op `/datamodel`. Ook de door One Identity gegenereerde datamodelmethoden komen door deze modifier heen.

Er wordt hier geen `IConfigService` gebruikt, geen Administration Portal-configuratie geregistreerd en geen tabel gelezen. De uitgecommentarieerde `Debugger.Launch()` staat wel hier, maar een breakpoint op die plaats toont alleen de opbouwfase.

### 4.2 De eerste uitbreiding: `CustomFilterRegistry.Apply()`

Bron: [CustomFilterRegistry.cs](src/CustomFilterRegistry.cs).

De methode slaat uitgeschakelde methoden en methoden met `AllowUnauthenticated` over. Voor een CRUD-model met leesoperatie gebeurt vervolgens het volgende:

1. Maak of hergebruik een `CustomFilterEndpoint` voor `method.Settings.Url`.
2. Voeg die handler toe aan `crud.Read.ClauseProviders`. Dit is de aansluiting op de uiteindelijke gegevensquery.
3. Laat `CustomFilterParameterValidator.Install()` de standaardparametervalidator decoreren.
4. Voeg `CustomFilterRouteProvider(endpoint, false)` toe voor de concrete leesroute.

Voor een gegenereerde `/datamodel`-methode zoekt de registry de eerder geregistreerde bovenliggende endpoint-handler. Alleen als die bestaat, voegt zij `CustomFilterRouteProvider(parent, true)` toe. Een willekeurige URL die eindigt op `/datamodel` krijgt dus niet automatisch customfilters.

Herhaald toepassen voegt de eigen componenten niet nogmaals toe. De dictionary in de registry bewaart endpoint-handlers, geen databaseconfiguratie.

### 4.3 De concrete routes: `CustomFilterRouteProvider.CreateRoutesAsync()`

Bron: [CustomFilterRouteProvider.cs](src/CustomFilterRouteProvider.cs).

Bij de gewone leesmethode bewaart de handler de bestaande routeparameternamen. Vervolgens decoreert de routeprovider alleen het GET-verb van de eigen basisroute met `CustomFilterCacheVerb`.

Bij het datamodel voegt hij bovendien `CustomFilterDataModelValidator` toe en vervangt hij de `JsonResponseBuilder` door `UserDataModelResponseBuilder`. Deze wrapper behoudt de oorspronkelijke formatter en contenttype-matcher en vult het geproduceerde `DataModel` aan vóór JSON-serialisatie.

De plugin creëert geen nieuwe CRUD-endpoints en schrijft geen ruwe HTTP-responsebody om. De customparameternamen worden niet aan de gedeelde routeparameterlijst toegevoegd. De aangepaste validator accepteert ze later op basis van de zichtbare configuratie van het request.

### 4.4 Wat betekent de algemene koppeling?

Ook een geschikt endpoint zonder configuratierecord krijgt de handlers. Dat is bewust: alle databaselezingen moeten via een ingelogde gebruiker verlopen, terwijl API-routes eerder worden opgebouwd. De plugin kan de database daarom niet tijdens `Build()` gebruiken om de registratie tot een endpointnamenlijst te beperken.

De algemene koppeling maakt het mogelijk later een record voor een bestaand endpoint toe te voegen zonder de routeconfiguratie opnieuw op te bouwen. Er ontstaat pas een zichtbare filtergroep wanneer de gebruiker een passend record met opties kan lezen.

## 5. Waar en hoe de configuratie wordt gelezen

### 5.1 De aanroepketen

```text
CustomFilterEndpoint.LoadVisibleAsync(request, ct)
  → CustomFilterRequestCache.LoadAsync(request, endpoint, loader, ct)
    → CustomFilterSessionCache.Shared.LoadAsync(request, endpoint, loader, ct)
      → loader(request.Session, ct)                 alleen indien nodig
        → CustomFilterRepository.LoadAsync(session, endpoint, ct)
          → session.Permissions().GetPermissionsAsync(...)
          → session.Source().GetCollectionAsync(...)
          → CustomFilterRepository.FromValues(...)
```

De standaardloader wordt in de constructor van `CustomFilterEndpoint` vastgelegd. Hij gebruikt de methodenaam van het CRUD-model als endpointselectie. Dat voorkomt dat een client via een extra parameter een ander configuratie-endpoint kiest.

### 5.2 De daadwerkelijke databaselezing

Bron: [CustomFilterRepository.cs](src/CustomFilterRepository.cs).

De repository controleert eerst `permissions.CanSee` voor `CCC_CustomFilters`. Zonder tabelleesrecht retourneert zij een lege lijst en wordt de configuratietabel niet als collectie opgehaald. Als de tabel leesbaar is, bouwt zij een One Identity `Query` met deze logische voorwaarden:

```sql
(XMarkedForDeletion = 0 OR XMarkedForDeletion IS NULL)
AND CCC_EndPoint = <de methodenaam van dit endpoint>
```

Dit is een weergave van de selectie, geen letterlijk uitgevoerd SQL-script. De endpointwaarde wordt opgenomen via `session.SqlFormatter().Comparison(...)` en de voorwaarden worden gecombineerd met `AndRelation(...)`.

De geselecteerde kolommen zijn `UID_CCC_CustomFilters`, `CCC_EndPoint`, `CCC_UrlParameter`, `CCC_Title`, `CCC_Description` en `CCC_Options`. De records worden geordend op UID en geladen met `EntityCollectionLoadType.BulkReadOnly` via de One Identity-objectlaag. De leesrechten van de aangeleverde sessie blijven daarmee van toepassing.

Daarna volgt nog een controle op de genormaliseerde endpointnaam voordat de JSON wordt geparst. De in-memoryvergelijking is `StringComparison.Ordinal`. Gebruik daarom de exacte schrijfwijze van het relatieve endpoint, zonder spaties, prefix of voor-/achterliggende slash. Het achteraf trimmen maakt een verkeerd opgeslagen endpoint niet alsnog vindbaar door de eerdere databasevoorwaarde.

Er bestaat ook een overload zonder endpointargument. De normale endpoint-flow gebruikt de overload mét endpoint; de aanwezigheid van de andere overload betekent niet dat elk request de volledige tabel leest.

### 5.3 Parser en validatie zijn verschillende stappen

`FromValues()` zet de databasekolommen om naar `CustomFilter` en parseert het JSON-formaat en de operator. `LoadVisibleAsync()` controleert vervolgens onder andere conflicterende parameternamen. `CustomDynamicFilter.ValidateOptions()` controleert de inhoud van de opties.

Dit onderscheid is relevant bij fouten: een JSON-parsefout ontstaat tijdens het vullen van de sessiecache en wordt niet als geslaagde snapshot bewaard. Een geparst record met bijvoorbeeld een dubbele optiewaarde kan al in die snapshot zitten; de latere validatie blijft dan falen tot verversing of een nieuwe sessie.

## 6. De volledige datamodel-flow

Voorbeeldrequest: `GET /portal/itshop/requests/datamodel`.

```mermaid
sequenceDiagram
    participant C as Client
    participant O as One Identity
    participant V as CustomFilterDataModelValidator
    participant E as CustomFilterEndpoint
    participant K as Request- en sessiecache
    participant R as Repository via request.Session
    participant W as UserDataModelResponseBuilder
    C->>O: GET endpoint/datamodel
    O->>V: ValidateAsync
    V->>E: GetVisibleParameterNamesAsync
    E->>K: LoadAsync
    opt Cache moet worden gevuld
        K->>R: Lees zichtbare records voor endpoint
        R-->>K: Geparste filterrecords
    end
    K-->>E: Snapshot
    E-->>V: Namen van groepen met opties
    V-->>O: Bij zichtbare opties: markeer cache-bypass
    alt Geen zichtbare opties en OOTB-responsecachehit
        O-->>C: Bestaand standaarddatamodel
    else Datamodel moet worden opgebouwd
        O->>W: Maak responseobject
        W->>O: Oorspronkelijke ObjectFactory
        O-->>W: OOTB DataModel
        W->>E: AddToDataModelAsync
        E->>K: Hergebruik dezelfde request-snapshot
        E-->>W: DataModel met zichtbare customgroepen
        W-->>C: Geserialiseerde metadata
    end
```

De datamodelvalidator draait vóór de keuze voor een gecachte response. Hij leest via dezelfde caches welke groepen opties hebben. Met zichtbare opties markeert hij het request om de standaardresponsecache te omzeilen. Zonder zichtbare opties blijft de normale cache beschikbaar.

Wanneer de objectfactory wordt uitgevoerd, bouwt One Identity eerst het standaarddatamodel. Daarna doet `AddToDataModelAsync()` het volgende:

1. Haal dezelfde configuratiesnapshot voor dit request op.
2. Controleer ook op conflicten met filtergroepen die al in het oorspronkelijke datamodel zitten.
3. Maak per zichtbaar record via `ForThisRequest()` een `CustomDynamicFilter`.
4. Vraag de opties op via `GetOptionsAsync(request, ct)`.
5. Sla groepen zonder opties over.
6. Voeg een `DataModelFilter` toe met `Name`, `Description`, `Delimiter` en `Options`.

De mapping is:

| Datamodelveld | Inhoud |
| --- | --- |
| `Name` | `CCC_UrlParameter`. |
| `Description` | `CCC_Title` met ` (OR)` of ` (AND)` erachter. Dit is de zichtbare groepsnaam. |
| `Delimiter` | `,`, waardoor de standaardfrontend meerdere keuzes kan doorgeven. |
| `Options[].Value` | `ParameterValue` uit de JSON. |
| `Options[].Display` | `DisplayName` uit de JSON. |

`CCC_Description` wordt wel ingelezen en doorgegeven aan het filterobject, maar in deze datamodeluitbreiding wordt het zichtbare `Description`-veld gevuld met de titel plus operator. De JSON bevat geen SQL-clausules of gebruikers-UID uit de configuratie.

Bij toegevoegde filters ontstaat een nieuw `DataModel`. De oorspronkelijke `Properties`, `GroupInfo`, `Configurations`, `DefaultConfigId`, `AllowExport` en standaardfilters worden overgenomen. Het oorspronkelijke object wordt niet gemuteerd. Als er niets wordt toegevoegd, wordt het oorspronkelijke object teruggegeven. Customgroepen worden achter de bestaande filters aangehecht.

## 7. De volledige flow van een filterverzoek

Voorbeeldrequest: `GET /portal/itshop/requests?custom_filter=myRequests,requestedByMe`.

### 7.1 Eerst parametercontrole

Bron: [CustomFilterParameterValidator.cs](src/CustomFilterParameterValidator.cs).

De wrapper roept altijd eerst de oorspronkelijke validator aan. Voor GET op de betreffende basisroute vergelijkt hij vervolgens de ruwe queryparameternamen met de statisch bekende routeparameters.

Als er geen onbekende namen zijn, retourneert hij direct de oorspronkelijke uitkomst. Er wordt dan geen customconfiguratie geladen. Anders vraagt hij de namen op van zichtbare groepen met ten minste één optie.

Hij vervangt uitsluitend de fout voor onbekende parameters, `ApiServer0030`, door een nieuwe beoordeling: zichtbare customnamen zijn toegestaan; werkelijk onbekende of onzichtbare namen blijven fouten. Andere fouten, zoals een ongeldige standaardparameterwaarde, blijven behouden. `ThrowExceptionOnUnknownUrlParameters` wordt niet uitgeschakeld.

Zodra een zichtbare customparameter aanwezig is, wordt voor dit request de responsecache omzeild. Dat gebeurt ook bij een lege waarde. Parametercontrole vindt plaats voordat One Identity een eventueel gecachte response selecteert.

### 7.2 Daarna de geselecteerde filtergroepen bepalen

Via `crud.Read.ClauseProviders` roept One Identity `CustomFilterEndpoint.GetClausesAsync()` aan wanneer het de queryvoorwaarden verzamelt. Deze methode onderscheidt de bekende OOTB-parameters van de aanvullende parameters. Zonder aanvullende parameters retourneert zij direct een lege clausulelijst.

Voor iedere aanvullende parameter:

1. Zoek het record in de zichtbare configuratiesnapshot voor dit endpoint.
2. Weiger een onbekende parameter of een parameter die meerdere losse waarden heeft, zoals `?custom_filter=a&custom_filter=b`.
3. Sla een lege waarde over; die levert geen clausule op.
4. Maak een `CustomDynamicFilter` voor het record en roep `GetClausesAsync(request, value, ct)` aan.
5. Verzamel de teruggegeven clausules voor One Identity.

De validator accepteert alleen groepen met opties. Een groep met een lege optielijst verschijnt dus niet in het datamodel en levert ook geen toegestane customparameter op in de normale GET-flow.

### 7.3 Opties controleren en query beperken

`CustomDynamicFilter.GetClausesAsync()` splitst de waarde op komma's, zoekt iedere keuze in de zichtbare opties en weigert de volledige selectie als één waarde ontbreekt. Dubbele selecties worden verwijderd. Daarna bouwt hij de SQL-voorwaarde, logt deze en retourneert één `WhereClause` voor de groep.

```text
GET met customparameter
  → OOTB-authenticatie en requestopbouw
  → CustomFilterParameterValidator.ValidateAsync
    → zichtbare namen uit request-/sessiecache
    → zichtbare customparameter toestaan en responsecache omzeilen
  → OOTB verzamelt queryvoorwaarden
    → CustomFilterEndpoint.GetClausesAsync
      → ForThisRequest
        → CustomDynamicFilter.GetClausesAsync
          → optiecontrole
          → BuildClause(request.Session, opgeslagen voorwaarde)
          → AND/OR-combinatie
          → NLog
          → WhereClause
  → OOTB-query met standaardvoorwaarden en customclausules
  → gegevensresponse
```

Er is geen verplicht voorafgaand `/datamodel`-request: ook een rechtstreekse GET met een customparameter kan de configuratiecache vullen. Het datamodel helpt de client de beschikbare keuzes te ontdekken; de server valideert de selectie zelfstandig.

## 8. SQL-clausules en AND/OR

Bron: [CustomDynamicFilter.cs](src/CustomDynamicFilter.cs).

### 8.1 De gebruikersidentiteit invullen

`BuildClause()` leest `session.User().Uid`. In deze omgeving gaat het om de gebruikersidentiteit waarmee de voorwaarden op bijvoorbeeld `UID_PersonOrdered` worden ingevuld. Het is geen SQL-loginnaam of HTTP-sessie-ID.

De waarde wordt met `session.SqlFormatter().FormatValue(uid, ValType.String)` naar een SQL-literal omgezet en vervangt vervolgens exact `%UserID%` in de opgeslagen voorwaarde. De formatter verzorgt quoting en escaping. Schrijf daarom `UID_PersonOrdered = %UserID%`, zonder eigen quotes rondom de placeholder.

Zonder gebruikers-UID retourneert de methode `1=0`, ook wanneer de oorspronkelijke voorwaarde geen placeholder bevat. Er wordt dan niets gematcht.

De client stuurt alleen optie-identifiers; hij stuurt geen SQL. De opgeslagen `Clause` zelf is wel een SQL-fragment en wordt niet door de plugin inhoudelijk als veilige SQL-taal gevalideerd. Beheerrechten op deze configuratie zijn daarom betekenisvol. Bestaande autorisatie op de gegevensquery blijft daarnaast actief.

### 8.2 Combinatie binnen een groep

Stel dat twee geselecteerde opties na vervanging deze voorwaarden opleveren:

```sql
UID_PersonOrdered = N'voorbeeld-gebruiker'
UID_PersonInserted = N'voorbeeld-gebruiker'
```

Bij `Operator: "OR"` geeft de groep terug:

```sql
((UID_PersonOrdered = N'voorbeeld-gebruiker') OR (UID_PersonInserted = N'voorbeeld-gebruiker'))
```

Bij `Operator: "AND"`:

```sql
((UID_PersonOrdered = N'voorbeeld-gebruiker') AND (UID_PersonInserted = N'voorbeeld-gebruiker'))
```

Iedere losse voorwaarde krijgt bij meervoudige selectie haakjes, en de combinatie als geheel ook. Daardoor blijven bestaande `OR`-expressies binnen een optie correct gegroepeerd. Bij één unieke keuze wordt alleen die voorwaarde teruggegeven.

De operator uit de database bepaalt de combinatie; `Delimiter = ","` bepaalt alleen hoe meerdere keuzes in de URL worden overgedragen.

### 8.3 Combinatie tussen groepen

Verschillende parameters leveren afzonderlijke `WhereClause`-objecten op. One Identity combineert die beperkend met de overige queryvoorwaarden. Conceptueel:

```text
standaardvoorwaarden
AND autorisatievoorwaarden
AND (keuze A OR keuze B)      ← groep 1 met Operator OR
AND (keuze C AND keuze D)     ← groep 2 met Operator AND
```

De plugin biedt geen database-instelling om verschillende filtergroepen onderling met `OR` te combineren. De Info-log toont de eigen clausule per groep, niet de volledige door One Identity samengestelde SQL-query.

## 9. De drie cachelagen

Deze lagen hebben verschillende doelen. De vijf minuten gelden voor de configuratie, niet voor de resultaten van de gefilterde gegevensquery.

| Laag | Sleutel/bereik | Wat wordt bewaard? | Geldigheid |
| --- | --- | --- | --- |
| Requestcache | Werkelijk `IRequest`-object plus endpoint | Eén gedeelde taak/snapshot voor de configuratie in dit request | Zolang dit request bereikbaar is |
| Sessiecache | Werkelijk `ISession`-object plus login-groep, API-project en endpoint | Geparste `CustomFilter`-records, inclusief lege resultaten | Vijf minuten na een geslaagde laadactie |
| OOTB-responsecache | Door One Identity en het endpoint bepaald | De standaard HTTP-response | Bestaande productinstellingen; selectief omzeild door de plugin |

### 9.1 Requestcache: één consistente snapshot

`CustomFilterRequestCache` gebruikt een `ConditionalWeakTable<IRequest, ...>` met per endpoint een `Lazy<Task<IReadOnlyList<CustomFilter>>>`. De validator, het datamodel en de clausuleopbouw kunnen allemaal configuratie opvragen zonder meerdere onafhankelijke laadacties binnen hetzelfde request.

Het eerste gebruik kiest de snapshot. Ook als de vijf minuten gedurende het request verstrijken, blijven latere stappen dezelfde snapshot gebruiken. Daardoor kan een parameter niet eerst op basis van configuratie A worden toegestaan en daarna op basis van configuratie B worden uitgevoerd.

De eerste loader voor hetzelfde request/endpoint wordt gebruikt. De loader die `ForThisRequest()` meegeeft, verwijst eveneens naar de al gekozen gegevens. Fouten in de eenmaal gekozen requesttaak blijven voor dat request fouten; een volgend request kan opnieuw proberen.

### 9.2 Sessiecache: vijf minuten, inclusief leeg

`CustomFilterSessionCache.Shared` gebruikt een zwakke verwijzing naar het daadwerkelijke `ISession`-object. Binnen die sessie is de sleutel:

```text
SessionGroup.Id + MethodSet.AppId + Endpoint
```

Ontbrekende groeps- of projectgegevens worden als lege string gebruikt. Het sessieobject zelf blijft altijd een vereiste. Er wordt niet uitsluitend op persoons-UID gecachet: twee logins van dezelfde persoon met verschillende sessieobjecten delen geen configuratie-entry.

De eigenschappen zijn:

- **Vaste termijn:** vijf minuten vanaf het moment waarop het laden succesvol is afgerond. Cachehits verlengen de termijn niet.
- **Ook nul records:** een lege lijst, waaronder het resultaat bij ontbreken van tabelleesrecht, wordt eveneens vijf minuten bewaard.
- **Op aanvraag verversen:** er is geen achtergrondtaak. Het volgende relevante request ziet de verlopen entry en laadt opnieuw.
- **Gelijktijdigheid:** `ConcurrentDictionary` en `Lazy<Task<Snapshot>>` delen een lopende laadactie voor dezelfde sleutel.
- **Proceslokaal:** iedere API-worker heeft zijn eigen cache. Er is geen gedeelde cache tussen servers of processen.
- **Geen fout als leeg resultaat:** een fout of annulering tijdens het laden levert geen succesvolle lege entry op. Verlopen gegevens worden niet alsnog als fallback teruggegeven.

`TimeProvider.GetTimestamp()` en `GetElapsedTime()` bepalen de leeftijd. De tests kunnen daardoor een eigen klok gebruiken zonder vijf echte minuten te wachten.

De cache gebruikt zwakke sessiesleutels om een afgesloten, verder niet meer gebruikte sessie niet zelf in leven te houden. Binnen een nog bereikbare sessie worden verlopen endpoint-entries pas bij volgend gebruik vervangen; er is geen timer die elke entry onmiddellijk na vijf minuten uit het geheugen verwijdert.

### 9.3 Annulering tijdens gedeeld laden

De eerste laadactie gebruikt het cancellation-token van het request dat die actie start. Andere requests wachten met hun eigen token:

- Annuleert alleen een wachtend request, dan blijft de lopende laadactie beschikbaar voor de andere requests.
- Annuleert het request dat de gedeelde laadactie bezit, dan kan een nog actief wachtend request die geannuleerde entry verwijderen en met zijn eigen token opnieuw laden.
- Een al geannuleerd request begint geen nieuwe laadactie.

De gecachete lijst wordt als read-only array aangeboden. Dit is geen diepe kopie van alle objecten. Behandel `CustomFilter`, zijn opties en hun collecties daarom overal als onveranderlijke gegevens.

### 9.4 Responsecache: bestaande werking behouden

`CustomFilterCacheVerb` is een wrapper om het oorspronkelijke `IRouteVerb`. De getter van `ResponseCacheKeyGenerator` geeft `null` terug wanneer voor dit request een bypass-vlag is gezet. Anders geeft hij de oorspronkelijke generator terug. De overige verb-eigenschappen worden doorgegeven.

De vlag staat in `request.Context.Items`, met een private sleutel van de endpoint-handler. De getter leest deze via de publieke `RequestScopeContext.Current`. Er wordt tijdens het request geen globale cachevlag veranderd.

| Request | Configuratie nodig? | OOTB-responsecache |
| --- | --- | --- |
| Gewone GET met alleen bekende standaardparameters | Nee | Ongewijzigd beschikbaar |
| GET met een zichtbare customparameter | Ja, via request-/sessiecache | Omzeild voor dit request |
| GET met onbekende of verborgen parameter | Ja, om zichtbare namen vast te stellen | Request wordt afgewezen |
| `/datamodel` zonder zichtbare groepen met opties | Ja, via request-/sessiecache | Ongewijzigd beschikbaar |
| `/datamodel` met zichtbare groepen met opties | Ja, via request-/sessiecache | Omzeild; metadata wordt opgebouwd |

Dat de responsecache beschikbaar blijft, betekent niet dat One Identity voor ieder endpoint responsecaching heeft ingeschakeld. De plugin behoudt de oorspronkelijke instellingen.

Een belangrijk detail: de datamodelvalidator controleert configuratie vóór een responsecachehit. Daardoor kan na het verlopen van een lege configuratie-entry een nieuw filter worden ontdekt, ook als er nog een gewone datamodelresponse in de OOTB-cache staat.

### 9.5 Verwachte belasting

Een gewone GET zonder aanvullende parameters voegt geen lezing van `CCC_CustomFilters` toe. Een `/datamodel`-request controleert wel de configuratiecache. Bij een geldige entry zijn dat geheugenoperaties; bij een ontbrekende of verlopen entry volgt een permissiecontrole en, bij leesrecht, één endpointgerichte collectiequery.

Onder normaal succesvol gebruik wordt die configuratie per sessie/groep/project/endpoint hoogstens eenmaal per vijf minuten opnieuw geladen. Nieuwe sessies, fouten, annuleringen, herstarts en meerdere API-processen kunnen extra laadacties veroorzaken. Dit is geen garantie op het aantal interne SQL-statements van de One Identity-objectlaag.

De kosten van de uiteindelijke filterquery hangen daarnaast af van de opgeslagen SQL-voorwaarden, tabellen en indexen. Er is geen millisecondegarantie of productiebenchmark aan deze codebeschrijving verbonden.

## 10. Alle productieclasses en ondersteunende typen

### 10.1 `CustomFilterProvider`

Bestand: [src/CustomFilterProvider.cs](src/CustomFilterProvider.cs).

- **Contract:** `IApiProviderFor<PortalApiProject>`, `IApiProvider`.
- **Verantwoordelijkheid:** toegangspunt bij de API-opbouw.
- **Belangrijkste methode:** `Build(IApiBuilder builder)` maakt de registry en registreert de modifier.
- **Toestand:** alleen een statische NLog-logger; geen gebruikersconfiguratie.

### 10.2 `CustomFilterRegistry`

Bestand: [src/CustomFilterRegistry.cs](src/CustomFilterRegistry.cs).

- **Verantwoordelijkheid:** geschikte methoden koppelen aan de eigen handlers; bovenliggende CRUD-methode en gegenereerd datamodel bij elkaar houden.
- **Belangrijkste methode:** `Apply(IMethod method)`.
- **Toestand:** `_endpoints`, een dictionary van exacte methodenaam naar `CustomFilterEndpoint`, opgebouwd tijdens registratie.
- **Grenzen:** slaat `Disabled` en `AllowUnauthenticated` over; leest de database niet; vult `Read.DynamicFilters` niet.

### 10.3 `CustomFilterEndpoint`

Bestand: [src/CustomFilterEndpoint.cs](src/CustomFilterEndpoint.cs).

- **Contract:** `IClauseProvider`.
- **Verantwoordelijkheid:** centrale coördinatie voor één endpoint, zowel voor metadata als filtertoepassing.
- **Toestand:** CRUD-model, configuratieloader, bij registratie verzamelde routeparameternamen en een private requestcontext-sleutel voor cache-bypass. Er staat geen actuele gebruikerssnapshot in een instanceveld.

| Methode/eigenschap | Rol |
| --- | --- |
| `Endpoint` | Leest de relatieve methodenaam uit het CRUD-model. |
| Constructor met CRUD-model | Maakt een loader die de repository endpointgericht aanroept. |
| Interne constructor met loader | Maakt isolatie en gecontroleerde data in tests mogelijk. |
| `SetRouteParameters()` | Bewaart de bekende namen uit de opgebouwde routes. |
| `NativeParameters()` | Combineert routeparameters, method parameters en namen van OOTB-filters tot de set standaardnamen. |
| `LoadVisibleAsync()` | Haalt de snapshot op; selecteert het endpoint; valideert namen, conflicten en opties. |
| `GetVisibleParameterNamesAsync()` | Geeft alleen namen van groepen met opties terug. |
| `BypassResponseCache()` | Zet de vlag in de context van dit request. |
| `IsResponseCacheBypassed()` | Leest de vlag uit de huidige requestcontext. |
| `AddToDataModelAsync()` | Voegt zichtbare groepen aan een nieuw datamodel toe. |
| `GetClausesAsync()` | Verwerkt aanvullende queryparameters en verzamelt hun `WhereClause`-objecten. |
| `ForThisRequest()` | Maakt registratiegegevens en een `CustomDynamicFilter` voor een record uit de snapshot. |
| `Invalid()` | Maakt een configuratiefout met de UID van het betrokken record. |

### 10.4 `CustomFilterRouteProvider` en `UserDataModelResponseBuilder`

Bestand: [src/CustomFilterRouteProvider.cs](src/CustomFilterRouteProvider.cs).

`CustomFilterRouteProvider` implementeert `IRouteProvider`. `CreateRoutesAsync()` maakt de koppeling met de concrete GET-verbs, legt de bestaande parameternamen vast en installeert de datamodelvalidator en responsewrapper waar nodig. `_isDataModel` bepaalt welke variant wordt uitgevoerd.

De private geneste class `UserDataModelResponseBuilder` erft van `JsonResponseBuilder`. Zijn objectfactory wacht eerst op `original.ObjectFactory(request, ct)`, controleert dat het resultaat een `DataModel` is en roept daarna `endpoint.AddToDataModelAsync(...)` aan. De wrapper bewaart formatter en contenttype-matcher.

Een niet-JSON-datamodelbuilder geeft een fout tijdens routeopbouw. Een builder die later geen `DataModel` teruggeeft, veroorzaakt een fout bij uitvoering. Dit zijn bewuste controlepunten voor incompatibele aanpassingen door een productupgrade of andere plugin.

### 10.5 `CustomFilterParameterValidator`

Bestand: [src/CustomFilterParameterValidator.cs](src/CustomFilterParameterValidator.cs).

- **Contract:** `IRequestValidator`; naam `CustomFiltering.ParameterValidator`.
- **`Install()`:** zoekt de OOTB-validator met volledige typenaam `QBM.CompositionApi.ApiManager.ParameterValidator` in de assembly van `IRequestValidator` en vervangt alleen die door een wrapper. Andere validators en hun volgorde blijven behouden.
- **`ValidateAsync()`:** behoudt de standaardcontroles, staat zichtbare extra namen toe en markeert de responsecache-bypass.
- **Toestand:** referenties naar oorspronkelijke validator en endpoint-handler.

De herkenning op typenaam en assembly is een expliciet upgrade-afhankelijk punt. De code gebruikt hiervoor geen reflection om private members aan te roepen. Als het product de standaardvalidator wijzigt, moet worden gecontroleerd of de wrapper nog daadwerkelijk wordt geïnstalleerd.

### 10.6 `CustomFilterDataModelValidator`

Bestand: [src/CustomFilterDataModelValidator.cs](src/CustomFilterDataModelValidator.cs).

Deze `IRequestValidator`, met naam `CustomFiltering.DataModelCache`, heeft als taak vóór de responsecachekeuze vast te stellen of er zichtbare customgroepen met opties zijn. `ValidateAsync()` zet dan de bypass-vlag. De methode retourneert zelf geen validatiefouten; fouten bij het lezen of valideren van de configuratie worden wel doorgegeven.

### 10.7 `CustomFilterCacheVerb`

Bestand: [src/CustomFilterCacheVerb.cs](src/CustomFilterCacheVerb.cs).

Deze `IRouteVerb`-wrapper verandert alleen de keuze van `ResponseCacheKeyGenerator` op basis van de huidige requestcontext. Eigenschappen zoals compressie, security-identifiers, result types, responsebuilder en clientproperties blijven gedelegeerd aan het origineel. De setter van de cachegenerator wordt eveneens doorgegeven; de requestafhankelijke logica zit in de getter.

### 10.8 `CustomFilterRequestCache`

Bestand: [src/CustomFilterRequestCache.cs](src/CustomFilterRequestCache.cs).

Statische helper met `LoadAsync()`. Hij koppelt één configuratietaak per endpoint aan een `IRequest` via zwakke sleutels en laat de sessiecache het laden of hergebruiken uitvoeren. Deze laag waarborgt consistentie binnen het request; hij bepaalt niet de vijfminutentermijn.

### 10.9 `CustomFilterSessionCache` en de geneste typen

Bestand: [src/CustomFilterSessionCache.cs](src/CustomFilterSessionCache.cs).

`CustomFilterSessionCache` beheert via `LoadAsync()` de proceslokale configuratiecache. `Shared` is de productie-instance, `Lifetime` is vijf minuten en de constructor krijgt een `TimeProvider` voor controleerbaar tijdgedrag.

| Genest type | Inhoud en doel |
| --- | --- |
| `CacheKey` | `readonly record struct` met groep, project en endpoint; gebruikt binnen één `ISession`. |
| `Snapshot` | Record met de read-only filterlijst en `LoadedAt`, het monotone tijdstip na geslaagd laden. |
| `Entry` | Bevat `Lazy<Task<Snapshot>> Pending` en `OwnerCancellation`, voor gedeeld laden en het herkennen van een geannuleerde eigenaar. |

Verwijderen gebeurt met een key/value-paar, zodat een request niet per ongeluk een inmiddels door een ander request vervangen entry verwijdert.

### 10.10 `CustomFilterRepository`

Bestand: [src/CustomFilterRepository.cs](src/CustomFilterRepository.cs).

Statische repository voor de tabelnaamconstante, permissiecontrole, queryopbouw, ophalen van rijen en omzetting naar modellen. `LoadAsync()` voert de objectlaaglezing uit. `FromValues()` parseert `CCC_Options`, bepaalt de operator en mapt de overige velden. De repository bezit geen connectie of gebruikersidentiteit; de aanroeper levert de sessie.

### 10.11 `CustomDynamicFilter`

Bestand: [src/CustomDynamicFilter.cs](src/CustomDynamicFilter.cs).

Dit is de implementatie van `IDynamicFilter`, gemaakt voor de metadata van één filtergroep. De gewone constructor gebruikt de endpointgerichte repository; de interne constructor accepteert een loader voor de reeds geladen snapshot of voor tests.

| Member | Rol |
| --- | --- |
| `UrlParameterName` | Naam uit `CustomFilterRegistration`. |
| `Description` | Beschrijving uit de registratie. |
| `Title` | Via `MultiLanguageStringData.FromWebTranslations()` opgebouwde titel voor het interfacecontract. De eigen datamodelwrapper gebruikt rechtstreeks de titel uit het record plus operator. |
| `Delimiter` | Altijd `,`. |
| `GetOptionsAsync()` | Zoekt de zichtbare configuratie en projecteert opties naar `DynamicFilterOption`. |
| `GetClausesAsync()` | Valideert de selectie, combineert voorwaarden en geeft één `WhereClause` terug. |
| `LoadConfigurationAsync()` | Hergebruikt de requestcache; zoekt op endpoint en parameter; weigert meerdere passende zichtbare records. |
| `ValidateOptions()` | Controleert operator, niet-lege waarden/clausules, unieke optiewaarden en het ontbreken van komma's in waarden. |
| `BuildClause()` | Vervangt `%UserID%` met de SQL-geëscapete UID uit de sessie. |

De class bepaalt geen eigen extra autorisatieregels voor individuele opties. Welke opties beschikbaar zijn, volgt uit het zichtbare configuratierecord en de geldige snapshot.

### 10.12 `CustomFilterRegistration`

Bestand: [src/CustomFilterRegistration.cs](src/CustomFilterRegistration.cs).

Een openbaar sealed record met `MethodName`, `UrlParameter`, `Title`, `Description` en init-only `RecordUid`. Dit is metadata voor een `CustomDynamicFilter` binnen de huidige request-flow. De naam betekent hier niet dat het record bij startup in de globale API-configuratie wordt geregistreerd.

### 10.13 `CustomFilter` en `CustomFilterOperator`

Bestand: [src/CustomFilter.cs](src/CustomFilter.cs).

`CustomFilter` is het geparste configuratiemodel met `RecordUid`, `MethodName`, `UrlParameter`, `Description`, `Title`, `Operator` en `Options`. De properties zijn init-only. De standaardoperator is `CustomFilterOperator.Or`; `Options` is standaard leeg.

De enum `CustomFilterOperator` bevat precies `Or` en `And`. De parser vertaalt de JSON-strings naar deze waarden. Hij accepteert geen willekeurige SQL-operator.

### 10.14 `CustomFilterOption`

Bestand: [src/CustomFilterOption.cs](src/CustomFilterOption.cs).

Eén optie met init-only `ParameterValue`, `DisplayName` en `Clause`. `ParameterValue` is de clientwaarde, `DisplayName` het label en `Clause` blijft op de server. De class bevat zelf geen uitvoeringslogica.

## 11. Databasecontract en configuratievoorbeelden

### 11.1 Kolommen

De runtime-database volgt de gebruikerssessie. In deze omgeving is dat `OneIM10`; de productierepository bevat geen hardgecodeerde connectionstring of databasenaam.

| Kolom | Modelveld | Betekenis |
| --- | --- | --- |
| `UID_CCC_CustomFilters` | `RecordUid` | Identificatie voor logging en foutdiagnose. |
| `CCC_EndPoint` | `MethodName` | Exacte relatieve methodenaam, bijvoorbeeld `itshop/requests`. |
| `CCC_UrlParameter` | `UrlParameter` | Eigen queryparameter voor deze groep. |
| `CCC_Title` | `Title` | Titel voor de frontend; operator wordt toegevoegd. |
| `CCC_Description` | `Description` | Interne filterbeschrijving; niet de zichtbare titel in deze wrapper. |
| `CCC_Options` | `Operator` en `Options` | JSON met combinatieoperator en keuzes. |
| `XMarkedForDeletion` | Geen | Queryselectie: alleen `0` of `NULL` wordt opgehaald. |

Voorbeeld van een record: endpoint `itshop/requests`, parameter `custom_filter`, titel `Mijn aanvragen`, met deze `CCC_Options`:

```json
{
  "Operator": "OR",
  "Options": [
    {
      "ParameterValue": "myRequests",
      "DisplayName": "Aanvragen voor mij",
      "Clause": "UID_PersonOrdered = %UserID%"
    },
    {
      "ParameterValue": "requestedByMe",
      "DisplayName": "Door mij aangevraagd",
      "Clause": "UID_PersonInserted = %UserID%"
    }
  ]
}
```

De twee voorbeeldkolommen moeten bestaan in de querycontext van het gekozen endpoint. Het uitgebreidere voorbeeldbestand voor `itshop/requests` gebruikt subqueries op `PersonWantsOrg`.

Een ingekort datamodelresultaat voor dit record is:

```json
{
  "Filters": [
    {
      "Name": "custom_filter",
      "Description": "Mijn aanvragen (OR)",
      "Delimiter": ",",
      "Options": [
        { "Value": "myRequests", "Display": "Aanvragen voor mij" },
        { "Value": "requestedByMe", "Display": "Door mij aangevraagd" }
      ]
    }
  ]
}
```

Overige datamodelvelden en standaardfilters zijn voor dit voorbeeld weggelaten. SQL wordt niet meegestuurd.

### 11.2 Oud JSON-formaat

Een losse array met optieobjecten blijft ondersteund. Hiervoor gebruikt de parser `OR`:

```json
[
  {
    "ParameterValue": "myRequests",
    "DisplayName": "Aanvragen voor mij",
    "Clause": "UID_PersonOrdered = %UserID%"
  }
]
```

In het objectformaat zijn `Operator` en `Options` verplicht. De operatorwaarde wordt getrimd en hoofdletterongevoelig omgezet naar `OR` of `AND`. De JSON-propertynamen worden met de huidige parser wel exact verwacht: gebruik `Operator`, `Options`, `ParameterValue`, `DisplayName` en `Clause` zoals in de voorbeelden.

Een lege optielijst is toegestaan en verbergt de groep. Ongeldige JSON, een andere operator, `null` als optie-array of een `null`-optie zijn geen geldige lege configuratie.

### 11.3 Uniciteit en vergelijking

| Onderdeel | Huidige regel |
| --- | --- |
| Endpointvergelijking in de plugin | Exact, hoofdlettergevoelig (`Ordinal`). De SQL-selectie volgt daarnaast de databasecollatie. |
| Customparameternamen | Hoofdletterongevoelig. Per endpoint uniek binnen alle voor dezelfde gebruiker zichtbare records. |
| Botsing met standaardparameters | Niet toegestaan, ook niet alleen met andere hoofdletters. |
| Ongeldige tekens in parameternaam | Leeg/witruimte en namen met witruimte, `&`, `=`, `?` of `#` worden afgewezen. Dit is de huidige controle, geen algemene URL-parser. |
| Optiewaarden | Hoofdlettergevoelig, uniek binnen de groep, niet leeg en zonder komma. |
| Waarden in het request | Worden op komma gesplitst en niet getrimd. `a, b` bevat dus de keuze ` b`. |
| Herhaalde selectie | `a,a` wordt één voorwaarde. |
| Leeg element | `a,` of `a,,b` is ongeldig. |
| Herhaalde parameternaam | `?custom_filter=a&custom_filter=b` wordt afgewezen. |
| Lege parameterwaarde | Bij een zichtbare groep met opties: geen customclausule; de parametercontrole blijft gelden. |

### 11.4 Zichtbaarheid per gebruiker

Zichtbaarheid wordt bepaald door de One Identity-rechten op de tabel en records, niet door een eigen `UserId`- of rollenveld in deze plugin. Een gebruiker krijgt de opties uit zijn zichtbare records. De code interpreteert geen afzonderlijke toegangsregel per JSON-optie.

Verschillende gebruikers kunnen verschillende records met dezelfde endpoint-/parametercombinatie zien. Dat werkt zolang één gebruiker niet tegelijkertijd meer dan één van die records ziet. Twee zichtbare records met dezelfde parameter voor hetzelfde endpoint zijn een configuratiefout.

Leesrechten op de benodigde kolommen moeten ook toereikend zijn. Gewone fouten in de objectlaag worden doorgegeven; alleen de expliciet vastgestelde afwezigheid van tabelleesrecht wordt als lege configuratie behandeld.

### 11.5 Meegeleverde beheerbestanden

| Bestand | Doel en gedrag |
| --- | --- |
| [CustomFilterOptions.json](configuration/CustomFilterOptions.json) | Voorbeeld met zes opties: `myRequests`, `requestedByMe`, `myProducts`, `myTeamsProducts`, `myPendingRequests`, `myExpiringProducts`. Bevat `Operator: "OR"`. Wijzigen van dit bestand verandert de runtime niet. |
| [Set-FilterOperator.sql](database/Set-FilterOperator.sql) | Wijzigt de operator en bewaart de opties. Vereist een expliciete `@ExpectedDatabase` en `@Uid` voor de eigen omgeving. Standaard preview met `@Apply = 0`; `@Apply = 1` schrijft. Controleer de doel-UID. |
| [Replace-CustomFilterOptions.sql](database/Replace-CustomFilterOptions.sql) | Historisch vervangscript voor zes opties in arrayformaat. Controleert database, doelrecord en oorspronkelijke hash en test voorwaarden met voorbeeldidentiteiten. Staat standaard op preview (`@Apply = 0`); schrijven vereist ook de gecontroleerde `@OriginalHash`. Geen generiek migratiescript. |
| `database/backups/CCC_CustomFilters.before-options-replacement.json` | Voorbeeldlocatie voor lokale back-ups, uitgesloten van deze repository en geen runtimebron. |

Geen van deze scripts wordt automatisch door bouwen, starten of gewone regressietests uitgevoerd.

## 12. Live toevoegen, wijzigen en verwijderen

Voor een nieuw filter moet het betreffende API-endpoint al bestaan en geschikt zijn voor de algemene koppeling. De plugin maakt op basis van een record geen nieuwe API-route. Voor zichtbaarheid in de standaardfrontend moet het endpoint bovendien een datamodel aanbieden.

De gebruikelijke beheerflow is:

1. Bepaal de exacte relatieve endpointnaam en een vrije parameternaam.
2. Maak of wijzig het actieve record in `CCC_CustomFilters`, met geldige JSON en passende leesrechten.
3. Laat de configuratiecache verlopen of meld aan met een daadwerkelijk nieuwe gebruikerssessie.
4. Vraag het datamodel opnieuw op of vernieuw de pagina.
5. Controleer de zichtbare opties, voer een selectie uit en controleer de gelogde clausule.

Een wijziging in titel, parameternaam, opties of operator vereist geen codewijziging, rebuild of API-herstart. Toevoegen aan een ander, reeds voorbereid endpoint evenmin. Een nieuwe codeversie vereist wel deployment en opnieuw laden van de plugin.

Voorbeeld van de tijdlijn:

| Tijd | Gebeurtenis | Gevolg |
| --- | --- | --- |
| 10:00:00 | Gebruiker A vraagt een datamodel op; laden voltooit en levert geen filters op. | Lege snapshot is geldig tot 10:05:00. |
| 10:01:00 | Een beheerder voegt een voor A zichtbaar filter toe. | De bestaande snapshot verandert niet. |
| 10:02:00 | A vernieuwt de pagina met dezelfde sessie. | Nog steeds geen filter, door de geldige lege snapshot. |
| 10:05:00 of later | A doet het volgende relevante request. | De plugin leest opnieuw en kan het nieuwe filter tonen. |

Er is geen push naar reeds geopende pagina's en geen automatisch beheerendpoint om de cache te legen. Iedere sessie en iedere API-worker heeft een eigen tijdlijn. Intrekken van recordzichtbaarheid, verwijderen van opties en veranderen van `OR` naar `AND` worden eveneens pas na verversing van de snapshot verwerkt. Daarnaast kan One Identity zelf permissiegegevens aan een sessie koppelen; opnieuw aanmelden kan nodig zijn na rechtenwijzigingen.

Heeft de frontend een oude selectie vastgehouden terwijl de nieuwe snapshot die optie niet meer bevat, dan wordt de selectie afgewezen. Na verversing van het datamodel kan de gebruiker opnieuw kiezen.

## 13. Logging met NLog

Alle eigen loggers gebruiken exact:

```csharp
LogManager.GetLogger("Custom Filtering")
```

De tekstmeldingen beginnen met `CustomFiltering:`. De loggernaam bevat wel een spatie; het tekstvoorvoegsel niet. De API Server bepaalt targets, niveaus, bestandsnamen en layouts. De plugin installeert geen eigen NLog-configuratie.

Een regel voor een reeds bestaande target kan bijvoorbeeld zijn:

```xml
<logger name="Custom Filtering" minlevel="Info" writeTo="logFile" />
```

`logFile` moet in de serverconfiguratie bestaan. Stem dit af met eventuele algemene regels zoals `name="*"` om dubbele uitvoer te voorkomen. Gebruik in de layout `${logger}` om de eigen logger terug te zien en `${exception:format=tostring}` voor foutdetails.

| Niveau | Wat staat er onder andere op? |
| --- | --- |
| `Info` | Activeren van handlers, succesvolle cachevulling met aantal records en 300 seconden, aantal geladen opties en uiteindelijke customclausule. Verschillende hogere laad-/clausuleroutines loggen annulering ook hier. |
| `Debug` | Endpointregistratie, tabelleesrecht, collectiequery, cachemissers, hits/gedeelde laadacties, vervallen entries, zichtbare groepen en toegestane parameters. De sessiecache logt annulering hier. |
| `Trace` | Geselecteerd aantal opties en de operator bij clausuleopbouw. |
| `Warn` | Afgewezen onbekende/verborgen parameters of niet-beschikbare opties. |
| `Error` | Fouten bij laden, configuratievalidatie en clausuleopbouw, met exception. |

### 13.1 De uiteindelijke clausule controleren

Zoek naar `Final custom filter clause`. De melding bevat record-UID, endpoint, parameter, `AND`/`OR`, geselecteerde waarden en de samengestelde voorwaarde. Bijvoorbeeld, met een fictieve UID:

```text
CustomFiltering: Final custom filter clause for record voorbeeld-record,
endpoint itshop/requests, parameter custom_filter, operator OR,
selected options myRequests,requestedByMe:
((UID_PersonOrdered = N'voorbeeld-gebruiker') OR (UID_PersonInserted = N'voorbeeld-gebruiker'))
```

De layout en regeleinden hangen af van de server; dit voorbeeld is afgebroken voor leesbaarheid. De werkelijke voorwaarde bevat al de ingevulde identiteit. Dit is nuttige diagnostiek, maar betekent ook dat de logs een gebruikers-UID en SQL-structuur kunnen bevatten.

### 13.2 Een laadmelding is niet altijd een databasequery

`CustomDynamicFilter.LoadConfigurationAsync()` kan melden dat opties zijn geladen terwijl deze uit de cache kwamen. De stopwatch in die methode meet het opzoeken en valideren, niet uitsluitend database-I/O.

Gebruik voor het vaststellen van een echte verversing de combinatie van `Session cache miss`, `Reading active records` en `Cached ... filter records`. Bij geen tabelleesrecht is er wel een cachevulling met nul records, maar geen collectiequery. `Session cache hit or shared load` betekent dat een bestaand resultaat of een al lopende laadactie is gebruikt.

## 14. Debuggen en foutdiagnose

### 14.1 Breakpoints per vraag

| Wat wil je controleren? | Breakpoint |
| --- | --- |
| Wordt de plugin geladen en de modifier geregistreerd? | `CustomFilterProvider.Build()` |
| Krijgt een specifiek endpoint de handlers? | `CustomFilterRegistry.Apply()`; bekijk `method.Settings.Url`. |
| Wordt de gegenereerde datamodelroute gedecoreerd? | `CustomFilterRouteProvider.CreateRoutesAsync()` met `_isDataModel == true`. |
| Waarom wordt wel/niet de responsecache gebruikt? | `CustomFilterDataModelValidator.ValidateAsync()` of `CustomFilterParameterValidator.ValidateAsync()`, daarna `CustomFilterCacheVerb.ResponseCacheKeyGenerator`. |
| Waar begint het lezen bij een gebruikersrequest? | `CustomFilterEndpoint.LoadVisibleAsync()` |
| Waarom wordt geen databasequery uitgevoerd? | `CustomFilterSessionCache.LoadAsync()`; bekijk bestaande entry en leeftijd. |
| Welke query en sessie worden gebruikt? | `CustomFilterRepository.LoadAsync()`; bekijk `session`, `endpoint`, permissies en `query`. |
| Wordt JSON correct omgezet? | `CustomFilterRepository.FromValues()` |
| Waar verschijnt de frontendgroep? | `CustomFilterEndpoint.AddToDataModelAsync()` |
| Welke selectie komt binnen? | `CustomFilterEndpoint.GetClausesAsync()` |
| Hoe wordt AND/OR opgebouwd? | `CustomDynamicFilter.GetClausesAsync()` |
| Welke identiteit wordt ingevuld? | `CustomDynamicFilter.BuildClause()` |

`Debugger.Launch()` in `Build()` laat dus geen databaselezing zien: die bestaat daar niet. Voor het ophalen van configuratie moet een geauthenticeerd request een cachemiss veroorzaken.

### 14.2 Veelvoorkomende symptomen

| Symptoom | Controle en verklaring |
| --- | --- |
| `The request contains undefined parameters (custom_filter)` | Controleer geladen DLL, installatie van de wrapper, GET op de basisleesroute, exacte endpointconfiguratie en zichtbaarheid van een groep met opties. De fout ontstaat in de validatiefase, vóór het uitvoeren van customclausules. |
| Geen filter in `/datamodel` | Controleer of de route gekoppeld is, of tabelleesrecht bestaat, of de gebruiker het record ziet, of het actief is, of het endpoint exact overeenkomt en of de optielijst niet leeg is. Denk ook aan een gecachte lege lijst. |
| Nieuw record is nog niet zichtbaar | Bestaande sessiecache kan maximaal vijf minuten geldig blijven; vraag daarna het datamodel opnieuw op. |
| Een dropdown in plaats van losse selectievakjes | De frontend bepaalt de presentatie. `Delimiter = ","` maakt meervoudige selectie mogelijk; het schrijft geen specifiek visueel component voor. |
| HTTP 400 na selectie | Controleer verborgen/verwijderde opties, hoofdletters in waarden, lege elementen, spaties na komma's en herhaalde parameternamen. |
| Fout over conflicterende parameters | De gebruiker ziet dubbele namen of een naam botst met een standaardparameter/-filter. Controleer alle voor die gebruiker zichtbare records. |
| Configuratiefout blijft na databasecorrectie | Een semantisch ongeldig maar succesvol geparst record kan nog in de snapshot zitten. Laat de cache verlopen of gebruik een nieuwe sessie. |
| Geen resultaten ondanks geldige optie | Bekijk de finale clausule en de ingevulde UID. Controleer of de voorwaarde past bij de endpointquery. Meerdere groepen worden met AND gecombineerd. Zonder UID wordt `1=0` gebruikt. |
| Geen eigen logmeldingen | Controleer NLog-regels voor `Custom Filtering`, het niveau, de target en of de verwachte DLL geladen is. |
| Fout over een niet-JSON-datamodel | Een productwijziging of andere plugin heeft de verwachte responsebuilder veranderd. Controleer routeopbouw en compatibiliteit. |

Fouten bij het lezen van de database worden niet stil omgezet in een lege configuratie. De plugin logt en geeft ze door. De uiteindelijke HTTP-weergave van zulke configuratie-/infrastructuurfouten volgt de exceptionafhandeling van de API Server. Expliciete ongeldige clientselecties en validatiefouten leveren HTTP 400 op.

## 15. Tests en verificatie

### 15.1 Uitvoeren

Het testproject is een consoleprogramma met eigen assertions, geen gebruikelijk xUnit/NUnit-testproject. Voer het uit met `dotnet run`; `dotnet test` alleen is hier niet het bedoelde bewijs dat de suite is uitgevoerd.

```powershell
# Voer uit vanuit de hoofdmap van de gekloonde repository.
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release
```

Succesvolle controles schrijven `PASS ...`. `TestEntry.RunAsync()` retourneert exitcode 0 bij succes en 1 bij een exception. De standaardrun gebruikt testdoubles en product-DLL's, maar leest niet de live configuratiedatabase.

### 15.2 Testclasses en helpers

| Bestand/class | Controleert of ondersteunt |
| --- | --- |
| `Program.cs` / `TestEntry` | Laadt productassemblies en native afhankelijkheden; voert de suites uit; verwerkt exitcodes en de optionele `--database`-vlag. |
| `FilterTests` | Idempotente registratie, geen globale filterlijst, uitsluiten van anonieme API's, kolommapping, JSON-formaten en optievalidatie. Bevat ook `Check`, `ExpectInvalid` en de modelhelper `Make`. |
| `RequestPipelineTests` | Scheiding tussen gebruikers, behoud van standaardmetadata, dynamische namen en groepen, verborgen filters, conflicten en integratie met de echte gegenereerde OOTB-datamodelroute. Bevat een requesthelper. |
| `ParameterValidationTests` | Reproduceert de oorspronkelijke onbekende-parameterfout met de echte validator; controleert zichtbare namen, verborgen namen, oorspronkelijke fouten, GET-scope en één gedeelde configuratielezing. |
| `CacheTests` | Voert de echte OOTB `CachedSelector` en `ResponseCache` uit voor gewone requests, customrequests en datamodellen; controleert behoud van standaardcaching en afzonderlijke cachebeslissingen. |
| `CacheTests.FixedKey` | Testimplementatie van `ICacheKeyGenerator` met een vaste sleutel. |
| `SessionCacheTests` | Exact vijf minuten, geen verlenging bij hits, lege entries, scheiding per sessie/groep/project/endpoint, gedeelde laadacties, annulering, fouten en NLog. |
| `SessionCacheTests.ManualClock` | Bestuurbare `TimeProvider`, zodat vervaltijden zonder echte wachttijd worden getest. |
| `RepositoryTests` | Tabelleesrechten, geen onnodige query, endpointvoorwaarde, SQL-escaping, annulering en hergebruik van de sessiecache. |
| `RepositoryTests.Stub<T>` | Algemene `DispatchProxy`-helper voor gecontroleerde implementaties van productinterfaces. |
| `DynamicFilterTests` | Opties per gebruiker, AND/OR-groepering, meervoudige selectie, afwijzen van ongeldige waarden, UID-escaping, geen identiteit, annulering en finale clausulelogging. Bevat sessie-/requesthelpers en `ExpectAsync<T>`. |
| `DatabaseTests` | Optionele leescontrole van werkelijk opgeslagen records en hun omzetting naar filtergroepen. |

De testbestanden staan in [tests](tests). Enkele integratietests gebruiken reflection om interne One Identity-testdoelen zoals `CachedSelector` te kunnen aanroepen; dat is testcode. Het productiepad vervangt geen private members via reflection.

### 15.3 Optionele databasecontrole

```powershell
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release -- --database
```

Deze test opent een eigen SQL-verbinding voor een leescontrole, standaard naar `localhost`, database `OneIM10`, met Windows-authenticatie. `CUSTOM_FILTER_TEST_CONNECTION` kan dit voor de test overrulen. Dit is geen productieroute van de plugin en bewijst niet welke records een ingelogde portalgebruiker via One Identity mag lezen.

De test verwacht actieve records en controleert de omzetting naar groepen. Hij is geen algemene controle voor iedere mogelijke database-inhoud; bijvoorbeeld bewust lege groepen passen niet bij de verwachting dat ieder gelezen record een groep oplevert. De beheerscripts worden niet uitgevoerd.

### 15.4 Wat na deployment nog gecontroleerd moet worden

Gebruik twee echte portalgebruikers met verschillende recordleesrechten. Controleer voor beiden het datamodel en probeer ook een handmatig ingevoerde, voor die gebruiker verborgen parameter. Test daarna één en meerdere opties, de finale clausule en het zichtbaar worden van een wijziging na cacheverval.

De bestaande regressietests controleren veel randgevallen, maar vervangen geen controle van de concrete tabelrechten, endpointquery, serverconfiguratie en frontend in de doelomgeving. Voor het schrijven van dit document zijn geen nieuwe runtimefunctionaliteit of nieuwe tests toegevoegd.

## 16. Bouwen en deployment

### 16.1 Projectinstellingen

| Instelling | Waarde |
| --- | --- |
| Target framework | `net10.0` |
| Huidige projectversie | `4.3.0` |
| Assemblynaam | `CCC.CustomFiltering.CompositionApi.Server.Plugin` |
| Root namespace | `CCC.CompositionApi.CustomFiltering` |
| SDK-selectie | `global.json`: `10.0.100`, `rollForward: latestFeature`, geen prereleases |
| Productmap, standaard | `E:\One Identity\OneIM10` |
| Referenties | `QBM.CompositionApi`, `QBM.CompositionApi.Server`, `QER.CompositionApi`, `QER.CompositionApi.Server.PlugIn`, `VI.Base`, `VI.DB`, `NLog`, `Microsoft.AspNetCore.SystemWebAdapters` |
| Framework reference | `Microsoft.AspNetCore.App` |

`OneIdentity.References.props` controleert of de vereiste DLL's bestaan. De productreferenties hebben `Private=false`: de API Server levert deze assemblies. De productie-csproj sluit `tests/**/*.cs` uit en maakt interne typen toegankelijk voor `CustomFiltering.Tests` via `InternalsVisibleTo`.

### 16.2 Buildcommando's

```powershell
# Voer uit vanuit de hoofdmap van de gekloonde repository.
dotnet build .\OneIdentityCustomFiltering.sln -c Release
dotnet build .\OneIdentityCustomFiltering.sln -c Debug
```

Een andere productmap kan worden geselecteerd met:

```powershell
dotnet build .\OneIdentityCustomFiltering.sln -c Release '-p:OneIdentityInstallDir=D:\OneIdentity\10'
```

De testloader gebruikt daarnaast de omgevingsvariabele `OneIdentityInstallDir`. Zorg bij een afwijkende installatie dat buildreferenties en runtime-testloader dezelfde productversie gebruiken:

```powershell
$env:OneIdentityInstallDir = 'D:\OneIdentity\10'
dotnet run --project .\tests\CustomFiltering.Tests.csproj -c Release
```

Release-output: `bin/Release/net10.0/CCC.CustomFiltering.CompositionApi.Server.Plugin.dll`. De Debug-variant staat onder `bin/Debug/net10.0`.

### 16.3 Deployment en versiecontrole

Deploy de plugin-DLL via het bestaande deploymentproces van de API Server. Lever voor debugdoeleinden de bijbehorende PDB mee. Laat geen oude providerassemblies met dezelfde functie naast de nieuwe versie actief. Laad de codeversie opnieuw door de betreffende API-applicatie te herstarten volgens het beheerproces.

Controleer de werkelijk geladen assembly en versie, de startupmelding, de gekoppelde endpoints en het gedrag met ingelogde gebruikers. Alleen een nieuwe DLL op schijf zetten bewijst niet dat het draaiende proces die al gebruikt.

Een codeversie wisselen leegt door de herstart ook de proceslokale caches. Voor gewone configuratiewijzigingen is een herstart niet nodig. De plugin vraagt geen Administration Portal-configuratie of afzonderlijke databasecredentials.

## 17. Ontwerpkeuzes, beperkingen en upgradepunten

### 17.1 Waarom aanvullende integratie naast `IDynamicFilter`?

De standaardinterface kan via `GetOptionsAsync(IRequest, ...)` opties en via `GetClausesAsync(IRequest, ...)` voorwaarden bepalen met de huidige gebruikerssessie. Bij normale registratie staan het aantal filterobjects en hun URL-parameternamen echter al in de gedeelde API-definitie.

Deze plugin laat juist ook het aantal groepen, hun namen, titels en endpointtoewijzing uit gebruikersafhankelijke records komen. Daarom worden geen gebruikersrecords aan `Read.DynamicFilters` toegevoegd. De registry sluit één algemene `IClauseProvider` aan, de datamodelwrapper voegt de zichtbare groepen toe en de parameterwrapper staat de bijbehorende namen toe.

Een eenvoudiger standaardregistratie is mogelijk wanneer vaste parameternamen en vooraf vastgelegde groepen acceptabel zijn. Dat is een andere functionele keuze. De huidige implementatie behoudt de dynamische opzet.

### 17.2 Verschil met de oorspronkelijke opzet

| Oorspronkelijke opzet | Huidige opzet |
| --- | --- |
| Configuratieobject via `IConfigService`/Administration Portal. | `CCC_CustomFilters` via de ingelogde gebruikerssessie. |
| Configuratie toegepast via `Build()` en later via de configuratiesetter. | `Build()` plaatst alleen algemene handlers; configuratie komt tijdens requests. |
| `IPredefinedFilter` in `Read.OptionalClauseProviders`. | Requestgebonden `IDynamicFilter` plus eigen metadata-, validatie- en queryaansluiting. |
| Gedeelde configuratie van groepen en opties. | Configuratie zichtbaar volgens de rechten van iedere gebruikerssessie. |
| Geen huidige sessie-/endpointcache en operatorinstelling. | Vijfminutencache, meervoudige selectie, AND/OR per groep en eigen logging. |

Ook de oorspronkelijke code gebruikte de requestsession bij het invullen van `%UserID%` voor een selectie. De verandering is dus niet dat pas nu een gebruikersidentiteit in de clausule voorkomt; vooral de configuratielezing en dynamische aansluiting zijn veranderd.

### 17.3 Bestaande grenzen

- De provider is voor `PortalApiProject`; andere API-projecten worden niet automatisch uitgebreid.
- De ondersteuning richt zich op bestaande geauthenticeerde CRUD-leesroutes en hun gegenereerde datamodel. Schrijfmethoden, willekeurige customroutes en alle mogelijke nevenroutes vallen niet automatisch onder dezelfde werking.
- Er komt geen nieuwe route bij door alleen een database-record toe te voegen.
- De statische OpenAPI-definitie bevat de per gebruiker bepaalde parameternamen niet. Clients ontdekken ze via het gebruikersdatamodel.
- De vijfminutencache stelt ook wijzigingen in zichtbaarheid, verwijderingen en operatorwijzigingen uit. De plugin biedt geen directe invalidatie of wijzigingsnotificatie.
- De plugin heeft geen beheerinterface, SQL-editor, SQL-parser of database-indexmigratie.
- De plaatselijke UI-presentatie wordt door de frontend bepaald. De plugin levert metadata, opties en een delimiter.
- Een ongeldig zichtbaar record kan het relevante datamodel of customfilterverzoek voor dat endpoint laten falen. De code slaat configuratiefouten niet stil over. Gewone datarequests zonder aanvullende parameters laden die configuratie niet.

### 17.4 Productpunten die bij upgrades gecontroleerd moeten worden

De volgende One Identity 10-producttypen verklaren de integratie en zijn relevante vergelijkingspunten bij een upgrade. Productbroncode is niet opgenomen in deze repository; raadpleeg hiervoor de gelicentieerde productmaterialen:

| Productbron | Waarom relevant? |
| --- | --- |
| `IDynamicFilter.cs` en `IBaseFilter.cs` | Contracten voor opties, clausules, delimiter, naam en titel. |
| `DataModelRouteProvider.cs` | Generatie van de datamodelroute, `JsonResponseBuilder` en standaardmetadata. |
| `EntityCollectionRouteBuilder.cs` | Opbouw van statische routeparameters voor standaardfilters. |
| `MethodRequestHandler.cs` | Authenticatie, validatie vóór responsecachekeuze en het gebruik van `ResponseCacheKeyGenerator`. |
| `EntityCollectionRequest.cs` en `CrudExtensions.cs` | Verzamelen en combineren van filter-/queryclausules. |
| `CachedSelector.cs` | Gedrag van de standaardresponsecache die voor customrequests wordt omzeild. |

Controleer daarnaast de naam/assembly van `ParameterValidator`, foutcode `ApiServer0030`, het bereik van `RequestScopeContext.Current`, de levensduur van het geauthenticeerde `ISession`-object en wijzigingen in de velden van `DataModel`. Nieuwe datamodelvelden worden niet vanzelf door de eigen objectinitialisatie overgenomen.

De documentatie van het project vermeldt eerdere lokale validatie tegen product-DLL's `10.0.470.1340`. Herhaal de integratietests met de werkelijk te deployen productversie; compileerbaarheid alleen bewijst de werking van deze aansluitpunten niet.

## 18. Wijzigingskaart voor onderhoud

| Gewenste wijziging | Begin hier | Controleer ook |
| --- | --- | --- |
| Ander databaseveld of extra configuratieveld | `CustomFilterRepository.FromValues()` en `CustomFilter` | Selectielijst, parsertests, voorbeeld-JSON en deze handleiding. |
| Andere endpointselectie | `CustomFilterRepository.LoadAsync()` en `CustomFilterRegistry.Apply()` | Exacte URL-vergelijkingen, cachekey, anonieme/nevenroutes en integratietests. |
| Andere zichtbare titel of frontendmetadata | `CustomFilterEndpoint.AddToDataModelAsync()` | Behoud van standaardmetadata en tests van geserialiseerde datamodellen. |
| Andere combinatie van opties | `CustomDynamicFilter.GetClausesAsync()` | Haakjes, dubbele/ongeldige keuzes, finale logregel, operatorparser en tests. |
| Extra placeholder | `CustomDynamicFilter.BuildClause()` | Bron van de waarde, SQL-formatter, lege identiteit en escapingtests. |
| Andere cacheduur | `CustomFilterSessionCache.Lifetime` | Tijdtests, rechten-/wijzigingslatentie, logging en documentatie. |
| Directe cache-invalidatie | Ontwerp rond sessie- én requestcache | Meerdere API-processen, lopende requests en consistentie van de gekozen snapshot. Dit bestaat nu niet. |
| Ondersteuning voor vaste standaardregistratie | Provider/registry en `Read.DynamicFilters` | Dit verandert de ondersteuning voor dynamische namen/groepen; beschouw het als architectuurwijziging. |
| Aanpassen van logging | De logger in de betrokken class | Exacte loggernaam `Custom Filtering`, exceptiondetails en NLog-tests. |

Behoud bij wijzigingen de volgende eigenschappen: databaselezingen gebruiken de ingelogde sessie; gedeelde routes bevatten geen gebruikerssnapshot; parametercontrole en uitvoering delen één snapshot; verborgen/ongeldige selecties worden afgewezen; standaardmetadata blijft intact; gewone requests behouden hun oorspronkelijke cachegedrag.

Werk bij een functionele wijziging de relevante tests, [README.md](README.md) en deze handleiding samen bij. Daarmee blijven het beheerbeeld en de feitelijke codeflow gelijklopen.
