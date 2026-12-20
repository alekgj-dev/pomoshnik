# Помошник – упатство за инсталација

*(English version below.)*

Ова упатство е за лицето што му помага (семејство, пријател). Не е потребно техничко знаење.
Помошник е гласовен помошник за компјутер: тој го држи **десниот Ctrl**, зборува на македонски,
а Помошник ги прави работите на компјутерот (Gmail, Facebook, YouTube, програми) и одговара гласно преку NVDA.

## 1. Што ви треба однапред

1. **Компјутер со Windows 10 или 11 (64-битен)** и интернет. Инсталацијата трае од 10 до 30 минути.
2. **Неговата Claude сметка со претплата Pro или повисока** (claude.ai). Треба да знаете со кој е-mail
   е отворена и да можете да се најавите (лозинка или код што стигнува на неговиот е-mail).
   Важно: користете ја **неговата** сметка, не вашата.
3. **ElevenLabs сметка и API клуч** (за препознавање на говорот):
   1. Отворете **elevenlabs.io** и најавете се (или отворете сметка).
   2. Отворете **„Developers“ → „API Keys“**.
   3. Кликнете **„Create API Key“**. Ако нуди ограничувања на клучот, оставете го неограничен
      или дозволете најмалку **„Speech to Text“** и **„User → Read“**.
   4. Копирајте го клучот (почнува со `sk_`) и чувајте го – ќе ви треба при инсталацијата.
4. Датотеката **PomoshnikSetup.exe**.

Не треба однапред да инсталирате ништо друго. Инсталацијата сама ги проверува и, само ако недостасуваат,
ги инсталира: Node.js, uv, Brave (со Google Chrome како резерва), Claude Code и NVDA (и македонски глас за Windows).

## 2. Предупредување од Windows (SmartScreen)

Инсталацијата не е дигитално потпишана, па Windows може да прикаже сина порака
**„Windows го заштити вашиот компјутер“** (англиски: *„Windows protected your PC“*).
Тоа е очекувано:

1. Кликнете **„Повеќе информации“** (*„More info“*).
2. Кликнете **„Сепак изврши“** (*„Run anyway“*).

## 3. Инсталација, чекор по чекор

1. Двоен клик на **PomoshnikSetup.exe**.
2. **Добредојдовте** → кликнете **„Следно“**.
3. **ElevenLabs клуч** → залепете го клучот во полето (Ctrl+V) → кликнете **„Следно“**.
   (Ако Помошник веќе бил инсталиран и клучот не е сменет, полето може да остане празно.)
4. **Кој да се повика за помош** → внесете име и телефон на лицето што ќе му помага (најчесто вие) и неговиот град
   (за временската прогноза) → кликнете **„Следно“**. Празните полиња не се менуваат, а сè може да се уреди и подоцна
   од Старт менито.
5. На следната страница оставете штиклирано **„Постави го NVDA на македонски јазик (интерфејс и глас)“**
   и кликнете **„Инсталирај“** (види подолу).
6. Се отвора **црн прозорец** што ги проверува и инсталира потребните програми. Не го затворајте.
   - Ако Windows праша **„Дали сакате да дозволите оваа апликација да прави промени?“** – кликнете **„Да“**.
   - Програмите што веќе постојат се прескокнуваат („веќе е инсталиран“).
7. **Најава во Claude:** ако Claude Code не е најавен, ќе се отвори прелистувач.
   Најавете се со **неговата** Claude сметка и кликнете **„Authorize“**. Потоа вратете се во црниот прозорец.
   Ако прозорецот побара код, копирајте го кодот од прелистувачот и залепете го во црниот прозорец
   (десен клик), па притиснете Enter.
8. Инсталацијата го проверува ElevenLabs клучот. Ако клучот не е прифатен, ќе ве праша повторно.
9. На последниот екран оставете ги штиклирани:
   - **„Отвори прелистувач за најава на сајтови (Gmail, Facebook, YouTube)“**
   - **„Отвори ги врските на Claude (Gmail, Календар, Drive)“**
   - **„Стартувај го Помошник“**

   и кликнете **„Заврши“**.

Ако нешто не успее, инсталацијата ќе понуди **„Обиди се повторно“**. Инсталацијата може безбедно да се
стартува повеќе пати – ништо не се губи, а она што веќе е инсталирано се прескокнува.

**NVDA на македонски.** Помошник ги изговара одговорите преку NVDA, па гласот на NVDA мора да зборува македонски.
Ако е штиклирано „Постави го NVDA на македонски јазик“, инсталацијата ги менува само деловите што уште не се на
македонски: јазикот на менијата на NVDA и гласот (македонскиот глас RHVoice „Suze“, или македонскиот глас на eSpeak
ако RHVoice не може). Македонски глас што веќе го користи не се менува. Ако NVDA е вклучен, ќе замолчи неколку секунди
и ќе се вклучи повторно. Пред промената се прави резервна копија `nvda.ini.pomoshnik-backup-<датум>` во папката
`%APPDATA%\nvda`. **Враќање:** исклучете го NVDA (NVDA+Q), во таа папка избришете го `nvda.ini`, преименувајте ја
резервната копија во `nvda.ini` и вклучете го NVDA (Ctrl+Alt+N). (Гласот RHVoice останува инсталиран; може да се
отстрани од менито на NVDA → „Tools“ → „Add-on Store“; тие менија сè уште не се преведени.)

**Македонски глас за Windows.** Ако NVDA е исклучен, Помошник зборува со гласот на Windows. Windows обично има само
англиски гласови, па инсталацијата го инсталира и македонскиот глас RHVoice „Suze“ за Windows (се презема од
GitHub; Windows ќе праша за дозвола – кликнете „Да“). Ако не успее, ништо не е расипано: со исклучен NVDA
Помошник тогаш само кажува на англиски „NVDA is off. Please start NVDA.“ Гласот се отстранува од
„Поставки → Апликации“ (RHVoice). Лиценца на гласот: CC BY-NC-ND 4.0 (UNICEF), јазичните податоци AGPL.

**Додаток за NVDA „Помошник – мост“.** Инсталацијата го додава и малиот додаток за NVDA „Помошник – мост“
(потребен е NVDA 2024.2 или понов). Со него Помошник зборува со истиот глас, но малку подлабоко, а NVDA молчи додека
Помошник работи и одговара, па двата не зборуваат еден преку друг; потоа NVDA еднаш кажува каде е фокусот.
Ако NVDA е вклучен, ќе се исклучи и повторно ќе се вклучи за неколку секунди. Другите додатоци и поставки на NVDA
не се менуваат. Без додатокот Помошник работи како порано. Се отстранува од NVDA → „Tools“ → „Add-on Store“.

## 4. Најава на Gmail, Facebook и YouTube (еднаш)

Помошник користи свој посебен **Brave** прелистувач (со вградено блокирање реклами за YouTube и Facebook, и со посебен
профил во `%LOCALAPPDATA%\Pomoshnik\brave-profile\`; ако Brave не е инсталиран, автоматски го користи Google Chrome
како резерва со профил `chrome-profile\`). Во него треба еднаш да се најавите на неговите сметки:

1. Старт мени → **„Помошник – најава на сајтови“** (или штиклирањето на крајот од инсталацијата).
2. Се отвора Brave со три јазичиња: Gmail, Facebook, YouTube. Најавете се на секое со **неговите** сметки
   (штиклирајте „Запомни ме“ / „Stay signed in“ ако се нуди).
3. Кога ќе завршите, **не мора да го затворате Brave** – тоа е истиот прелистувач што го користи Помошник.
   Ако Помошник веќе работи, јазичињата се отвораат во неговиот Brave.

Ако подоцна некој сајт побара повторна најава, Помошник ќе каже – тогаш повторете ги овие чекори.

**Надградба од постара верзија (со Chrome):** Помошник сега користи Brave со **нов** профил (`brave-profile`
наместо `chrome-profile`), па најавите од стариот Chrome профил **не важат**. По надградбата **еднаш** најавете
се повторно на Gmail, Facebook и YouTube (чекорите погоре). Последната страница од инсталацијата тогаш го пишува
ова со „ВАЖНО“, а штиклирањето гласи „…за ПОВТОРНА најава на сајтови…“.

**Brave без додатоци:** инсталацијата ги исклучува Brave Rewards, Wallet, VPN, Leo (AI), вестите на новото
јазиче, Talk, Playlist и Tor (Brave правила/policies во `HKCU\Software\Policies\BraveSoftware\Brave`), за NVDA
да не чита реклами и копчиња што не му требаат. Ова важи и за неговиот сопствен Brave, ако го користи – само ги
отстранува тие додатоци (во менито Brave може да пишува дека е „управуван од организација“). Деинсталацијата
ги брише. На YouTube, рекламите што ќе ги пропушти Brave Помошник ги исклучува (без звук) и ги прескокнува.
Помошник никогаш не внесува лозинки сам.

Не отворајте го тој профил на прелистувачот на друг начин (на пр. со копирана кратенка); користете го само
„Помошник – најава на сајтови“. Помошник сам го пали Brave кога му треба, а неговите јазичиња и музиката
остануваат отворени и кога ќе каже „нов разговор“.

## 4а. Gmail, Google Calendar и Google Drive преку Claude (препорачано, еднаш)

Помошник може да ги чита и праќа неговите е-пошти, да го чита календарот и датотеките на Google Drive
директно преку Claude (побрзо и посигурно од кликање низ Gmail). За тоа неговата Claude сметка треба да е
поврзана со неговата Google сметка:

1. На компјутер, отворете **claude.ai** и најавете се со **неговата** Claude сметка (истата со која е најавен Claude Code).
2. Отворете **Settings → Connectors** (Поставки → Конектори), адреса: `claude.ai/settings/connectors`.
3. За **Gmail**, **Google Calendar** и **Google Drive**: ако ги нема во листата, кликнете **„Browse connectors“**
   и додајте ги; потоа кликнете **„Connect“** покрај секој и најавете се со **неговата** Google сметка
   и дозволете пристап. Конектор што покажува „Connect“ уште не е поврзан.
4. Рестартирајте го Помошник (или рестартирајте го компјутерот).
5. Старт мени → **„Помошник – проверка“**: редот `INFO  Google connectors` треба да ги наведе
   „claude.ai Gmail“, „claude.ai Google Calendar“ и „claude.ai Google Drive“ со `(connected)`.
   `(needs-auth)` значи дека треба уште еднаш да кликнете „Connect“ на claude.ai.

Помошник ги користи само овие три конектори; другите конектори на сметката не му се достапни.
Без нив Помошник сепак работи – Gmail го користи преку прелистувачот.
Праќање, одговарање, препраќање и бришење е-пошта, како и менување на календарот и датотеките,
Помошник секогаш прво го чита и прашува.

## 5. Како тој го користи Помошник

- Помошник се стартува сам при вклучување на компјутерот и кажува:
  *„Помошникот е подготвен. Држете го десниот Контрол и зборувајте.“*
  NVDA треба да биде вклучен (NVDA се вклучува со **Ctrl+Alt+N**).
- **Држете го десниот Ctrl и зборувајте**, потоа пуштете. Растечки тон = почна снимањето, опаѓачки тон = заврши.
- Помошник кажува што прави и што се случило. На почетокот на подолга задача кажува една реченица што ќе прави
  („Во ред, ќе ги барам документите во Faks …“). Додека работи, кажува кога почнува нешто ново („Ја читам страницата
  на Gmail.“), најмногу еднаш на 8 секунди; ако 20 секунди ништо не кажал, кажува што сè уште прави. Се слуша и тивко
  „тикнување“ и тивок пулс. Ако на крајот прашува нешто, тонот на крајот се качува.
- **„докаде си“**, **„што правиш“**, **„колку уште“**, **„дали уште работиш“** додека работи – Помошник кажува колку
  долго работи, што прави сега и што направил досега, а задачата продолжува (не се прекинува).
- **„помалку детали“** / **„тивко работи“** / **„не ми кажувај сè уште работам“** – помалку зборува додека работи
  (тивко: само прва реченица и одговорот); **„повеќе детали“** / **„кажувај ми што правиш“** / **„детално“** – кажува
  секој чекор; **„нормално“** – назад на стандардно. **„исклучи ги потврдите“** / **„вклучи ги потврдите“** – дали на
  почетокот кажува што ќе прави (прашањата да/не пред испраќање и бришење остануваат). Истото е и во менито на иконата.
- Ако зборува додека Помошник работи (нешто друго), Помошник ја прекинува старата задача и ја прави новата.
  Ако каже **„стоп“**, **„доста“**, **„откажи“** или **„прекини“**, Помошник запира („Запрено.“).
- **Кратко притискање на десниот Ctrl** додека Помошник работи – го запира („Запрено.“).
- **Кратко притискање на десниот Ctrl** кога Помошник не работи – го повторува последното што го кажал.
- Кажете **„нов разговор“** за да започне одново (заборава што се зборувало досега; јазичињата и музиката остануваат).
  По 25 минути мирување, Помошник сам започнува нов разговор во позадина за да остане брз.
- **Универзален режим за читање (со допир):** за подолги е-пошти, веб-статии, документи или подолг текст од клипборд,
  Помошник го дели текстот на природни делови. **Кратко притискање на десниот Ctrl** = следен дел,
  **двапати** = претходен дел, **држете Ctrl** за да прашате нешто за тековниот дел, а **„излези“** го запира читањето.
- Додека Помошник работи и одговара, NVDA молчи (со додатокот „Помошник – мост“). **Кое било копче** (освен Ctrl)
  веднаш му го враќа NVDA; Помошник тогаш не кажува ништо повеќе, но задачата продолжува. **Ctrl** само го стишува
  говорот. Ако Помошник запре да одговара, NVDA сам проговорува по 5 секунди.
- Пред праќање, објавување, бришење или плаќање, Помошник (самата програма) чита точно што ќе направи
  (на пр. до кого, насловот и целиот текст) и прашува „Да го направам?“ со посебен тон –
  тој треба да го држи десниот Ctrl и да каже **„да“** или **„не“**. Ако не одговори за една минута, ништо не се прави.
- Ако некоја задача трае, Помошник веднаш кажува што прави („Барам на интернет.“, „Ја барам на YouTube.“,
  „Ги проверувам пораките.“), за да не молчи додека чека.
- Време: **„какво ќе биде времето утре?“** – Помошник сам ја проверува прогнозата (Open-Meteo, бесплатно), за
  градот од податоците за него (`city` во profile.json), инаку за Скопје; може да се каже и друг град.
- Музика: **„пушти Тоше Проески“** – Помошник сам ја наоѓа и пушта песната на YouTube, во позадина и без реклами
  благодарение на Brave (прозорецот на прелистувачот не излегува напред). **„друга“** – следниот резултат; **„паузирај“**, **„следна“**, **„погласно“**,
  **„што свири“** итн.
- Додека тој зборува и додека Помошник одговара, другите звуци (музика, видео) се стишуваат и потоа се враќаат.
  NVDA не се стишува. Поставка `duckLevel` во `%APPDATA%\Pomoshnik\settings.json`: 0–100, стандардно 15
  (процент од јачината); 100 = исклучено.
- Помошник работи во позадина: не му го зема прозорецот во кој работи. Прелистувачот на Помошникот (Brave) излегува напред само
  кога тој тоа ќе го побара („покажи ми“, „дај ми контрола“, „отвори Фејсбук“).
- **Брзи команди (веднаш, без Claude)** – само ако се кажат сами, без ништо додадено:
  - **„отвори File Explorer“** (или природно: **„сакам да ми го вклучиш File Explorer-от“**), **„отвори го калкулаторот“**,
    **„отвори бележник“**, **„отвори го Word-от“** (и Excel, PowerPoint, Chrome, Edge, Brave, Firefox, Viber, Skype,
    Teams, WhatsApp, Telegram, Zoom, Outlook, Spotify, VLC, Task Manager, Paint, **„отвори ги поставките“**, Control Panel),
    или име на друга програма од Start менито;
  - **„колку е часот“**, **„кој ден е денес“**;
  - **„какво е времето“**, **„какво ќе биде времето утре“**, **„времето во Охрид“**, **„дали ќе врне утре“**;
  - **„каде сум“** – кажува кој прозорец е отворен, каде е фокусот на NVDA и дали свири музика или е вклучен режим за читање;
  - **„помош“** – кратко објаснување што може да каже (приспособено на тековниот режим);
  - **„што ми е копирано“** – го чита текстот од клипбордот (ако е подолг, го отвора во режимот за читање со допир);
  - **поставки за глас и NVDA:** **„зборувај побрзо“**, **„зборувај побавно“**, **„подлабок глас“**, **„повисок глас“**,
    **„истиот глас како NVDA“**, **„нека NVDA зборува побрзо / побавно / погласно / потивко“**,
    **„врати како што беше“** (ја поништува последната промена), **„врати го стандардниот глас“**;
  - кога свири YouTube: **„пауза“**, **„пушти“**, **„следната песна“**, **„претходна песна“**, **„што свири“**,
    **„премотај напред“**, **„премотај назад“**, **„погласно“**, **„потивко“**;
  - **„доста“**, **„тишина“**, **„замолчи“**, **„стоп“** – веднаш молчи.

  Сè друго (на пр. „отвори го мејлот од Марија“) оди кај Claude како досега. Исклучување: `"fastCommands": false`
  во settings.json.
- **Брзо препознавање на говор:** стандардно е **вклучено** (говорот се препознава веднаш додека зборува; ако нешто не
  работи, Помошник сам се враќа на обичното препознавање). Може да се вклучи/исклучи од менито на иконата (долу десно)
  или со глас.

## 5а. Фејсбук – три начини

1. **Помошник чита (препорачано):** тој кажува **„читај ми го Фејсбук“**. Помошник ги чита објавите една по една
   (кој, кога, текстот; рекламите ги прескокнува). **Кратко притискање на десниот Ctrl** = следна објава,
   **двапати** = претходна. Држете Ctrl и зборувајте за оваа објава: „опиши ја сликата“, „прочитај ги
   коментарите“, „лајкни“, „напиши коментар …“ (коментарот секогаш прво го чита и прашува).
   **„излези“** или **„доста со Фејсбук“** – крај на читањето.
2. **Сам со NVDA:** **„отвори Фејсбук“** – Помошник го носи Фејсбук напред во Brave и кажува „Фејсбук е отворен,
   ваш е.“ Понатаму тој сам го користи со NVDA.
3. **Телефон:** апликацијата Facebook на телефон со **TalkBack** (Android) или **VoiceOver** (iPhone) е често
   најлесниот начин за долго листање. Вклучете го читачот на екранот во поставките за пристапност на
   телефонот и најавете го на Facebook. Ова не е дел од Помошник, но добро се надополнува.

Ако брзото читање престане да работи (Facebook го сменил изгледот), Помошник кажува дека ќе чита на побавен начин.
Поправка за тој што ви помага: датотеката `agent\readers\facebook.js` во папката на програмата (без нова
инсталација); проверка со `Pomoshnik.exe --test-reader`. Истото важи за YouTube: `agent\readers\youtube.js`.

## 5б. Контакти, податоци за него и кој да се повика

Старт мени → **„Помошник – контакти“** и **„Помошник – податоци за него“** (или преку менито на иконата долу десно).
Се отвора едноставен, пристапен прозорец **„Помошник – Контакти и податоци“** со две јазичиња (**„Контакти“** и
**„Податоци за него“**), кој работи целосно со тастатура и NVDA – нема потреба рачно да се уредува JSON (но има и
копче **„Отвори JSON во Notepad“** ако сакате). Промените важат веднаш, без рестарт. Контактите и податоците може
да се додаваат или менуваат и со глас (Помошник секогаш прво ги чита и бара потврда).

- **Контакти** (`contacts.json`): име, прекари, е-пошта, телефон, забелешка. Помошник ги наоѓа и кога името е изговорено
  или напишано поинаку (Марија / Marija, „Пецо“). Ако има двајца со слично име, прашува кој.
- **Податоци за него** (`profile.json`): име, град, омилени YouTube канали, радио/ТВ и белешки.
- **Име и телефон на помошникот** (`helperName` и `helperPhone`, се внесуваат уште при инсталацијата или во истото јазиче):
  кој да се повика кога нешто треба да се поправи. Тогаш Помошник кажува, на пример,
  „Јавете му се на Марко на 070 123 456 за да го поправи.“ Ако се празни, кажува
  „Контактирајте ги луѓето што ви го инсталираа Помошникот.“

Двете датотеки се во `%APPDATA%\Pomoshnik`. Помошник ги наоѓа и чита неговите документи (PDF, Word, текст) низ целата
негова корисничка папка (Documents, Desktop, Downloads, OneDrive, Pictures…) и другите дискови, без системските и
скриените папки: «најди го документот за договорот со Марко». По инсталацијата ги чита документите во позадина
(на голем компјутер и десетина минути); пребарувањето работи и дотогаш.

## 6. Ако нешто не работи

Старт мени → **„Помошник – проверка“**. Се отвора прозорец со по еден ред за секој дел
(`OK` = во ред, `FAIL` = проблем):

| Ред | Што значи `FAIL` | Што да направите |
|---|---|---|
| `claude` | Claude Code не е пронајден | Прифатете „поправка“ во прозорецот или стартувајте ја инсталацијата повторно |
| `claude logged in` | Claude не е најавен | Прифатете „поправка“ – ќе се отвори најава; најавете се со **неговата** сметка |
| `node/npx`, `uvx`, `browser` | Недостасува програма (Brave или Chrome) | Прифатете „поправка“ или стартувајте ја инсталацијата повторно |
| `NVDA running` | NVDA е исклучен | Вклучете го NVDA (Ctrl+Alt+N), па проверете повторно |
| `Windows Macedonian voice` (WARN) | Нема македонски глас за Windows (потребен само кога NVDA е исклучен) | Стартувајте ја инсталацијата повторно (кликнете „Да“ кога Windows ќе праша) |
| `NVDA bridge add-on` (WARN) | `missing` = додатокот не е инсталиран; `disabled` = исклучен во NVDA; `not connected` = NVDA не е рестартиран | Стартувајте ја инсталацијата повторно, вклучете го во „Add-on Store“, или рестартирајте го NVDA (NVDA+Q, па Ctrl+Alt+N) |
| `ElevenLabs key` | Нема клуч | Одговорете „Д“ на прашањето за нов ElevenLabs клуч |
| `agent files` | Оштетена инсталација | Стартувајте ја инсталацијата повторно |

Прозорецот за проверка сам нуди да ги поправи проблемите и да внесе нов ElevenLabs клуч.

Чести ситуации:

- **„Не ве слушнав“** – држете го десниот Ctrl додека зборувате и пуштете на крајот; проверете дали микрофонот не е исклучен (mute).
- **Сајт бара најава** – погледнете дел 4.
- **ElevenLabs клучот е сменет или истечен** – „Помошник – проверка“ → нов клуч.
- **Помошник не реагира** – рестартирајте го компјутерот (Помошник се стартува сам).
- **Помош од далеку** – испратете ги датотеките од папката `%LOCALAPPDATA%\Pomoshnik\logs`
  (залепете го ова во адресната лента на File Explorer) на тој што ви помага. Техничките дневници се чуваат 14 дена,
  а целосните разговори се чуваат одвоено само 3 дена (за приватност).
- **Деинсталација** – Поставки → Апликации → „Помошник“ → Деинсталирај. Ќе праша дали да ги избрише
  и поставките и најавите; изберете „Не“ ако ќе инсталирате повторно.

Приватност: снимениот глас се праќа на ElevenLabs за претворање во текст, а текстот на Claude (Anthropic)
преку неговата претплата. ElevenLabs клучот е зачуван шифриран само за неговата Windows сметка.

---

# Pomoshnik – setup guide (English)

This guide is for the person helping him (family, friend). No technical knowledge needed.
Pomoshnik is a voice assistant: he holds **Right Ctrl**, speaks Macedonian, and Pomoshnik operates the
computer (Gmail, Facebook, YouTube, programs) and answers out loud through NVDA.

## 1. What you need beforehand

1. **A Windows 10 or 11 (64-bit) PC** with internet. Setup takes 10–30 minutes.
2. **His own Claude account with a Pro (or higher) subscription** (claude.ai). Know which e-mail it uses and be
   able to sign in (password or a code sent to his e-mail). Use **his** account, not yours.
3. **An ElevenLabs account and API key** (speech recognition):
   1. Go to **elevenlabs.io** and sign in (or sign up).
   2. Open **"Developers" → "API Keys"**.
   3. Click **"Create API Key"**. If it offers key restrictions, leave it unrestricted or allow at least
      **"Speech to Text"** and **"User → Read"**.
   4. Copy the key (starts with `sk_`) and keep it for the installer.
4. The file **PomoshnikSetup.exe**.

Nothing else has to be installed first. Setup checks for, and installs only if missing:
Node.js, uv, Brave (with Google Chrome fallback), Claude Code and NVDA (plus a Macedonian Windows voice).

## 2. Windows SmartScreen warning

The installer is not code-signed, so Windows may show a blue **"Windows protected your PC"** screen
(Macedonian: «Windows го заштити вашиот компјутер»). This is expected:

1. Click **"More info"** («Повеќе информации»).
2. Click **"Run anyway"** («Сепак изврши»).

## 3. Installing, step by step

1. Double-click **PomoshnikSetup.exe**.
2. **Welcome** page → **«Следно»** (Next).
3. **ElevenLabs key** page → paste the key (Ctrl+V) → **«Следно»** (Next).
   (When reinstalling with an unchanged key, the box can be left empty.)
4. **Who to call for help** («Кој да се повика за помош») → enter the name and phone number of the person helping him
   (usually you) and his city (for weather forecasts) → **«Следно»** (Next). Empty fields are left unchanged, and
   everything can be edited later from the Start menu.
5. On the next page leave **«Постави го NVDA на македонски јазик (интерфејс и глас)»** (set NVDA to Macedonian)
   ticked and click **«Инсталирај»** (Install) – see below.
6. A **black console window** checks and installs the required programs. Do not close it.
   - If Windows asks **"Do you want to allow this app to make changes?"**, click **"Yes"**.
   - Programs that are already there are skipped («веќе е инсталиран» = already installed).
7. **Claude sign-in:** if Claude Code is not signed in, a browser opens. Sign in with **his** Claude account
   and click **"Authorize"**, then return to the black window. If it asks for a code, copy the code from the
   browser, paste it into the black window (right-click) and press Enter.
8. Setup validates the ElevenLabs key. If it is rejected, you are asked to enter it again.
9. On the last page leave all three boxes ticked – «Отвори прелистувач за најава на сајтови (Gmail, Facebook,
   YouTube)» (open the browser to sign in to sites), «Отвори ги врските на Claude (Gmail, Календар, Drive)»
   (open Claude connectors), and «Стартувај го Помошник» (start Pomoshnik) – and click **«Заврши»** (Finish).

If something fails, setup offers **«Обиди се повторно»** (Try again). Running setup again is always safe:
nothing is lost and anything already installed is skipped.

**NVDA in Macedonian.** Pomoshnik speaks its answers through NVDA, so NVDA's voice must speak Macedonian. With the
«Постави го NVDA на македонски јазик» box ticked, setup changes only what is not Macedonian yet: NVDA's menu language
and its voice (the RHVoice Macedonian voice "Suze", or eSpeak's Macedonian voice if RHVoice cannot be used). A
Macedonian voice he already uses is left alone. If NVDA is running it goes silent for a few seconds and restarts.
Before changing anything setup saves a backup `nvda.ini.pomoshnik-backup-<date>` in `%APPDATA%\nvda`.
**To undo:** quit NVDA (NVDA+Q), delete `nvda.ini` in that folder, rename the backup to `nvda.ini`, and start NVDA
(Ctrl+Alt+N). (The RHVoice voice stays installed; remove it in NVDA → Tools → Add-on Store if wanted.)

**Macedonian Windows voice.** When NVDA is off, Pomoshnik speaks with a Windows voice. Windows usually has only English
voices, so setup also installs the RHVoice Macedonian voice "Suze" for Windows (downloaded from GitHub; Windows asks
for permission – click "Yes"). If that fails nothing breaks: with NVDA off Pomoshnik then only says "NVDA is off.
Please start NVDA." in English. Remove the voice in Settings → Apps (RHVoice). Licence: voice CC BY-NC-ND 4.0
(UNICEF), language data AGPL.

**NVDA add-on «Помошник – мост» (Pomoshnik Bridge).** Setup also adds a small NVDA add-on (needs NVDA 2024.2 or
newer). With it Pomoshnik speaks in the same voice but a bit lower, and NVDA stays quiet while Pomoshnik works and
answers, so the two never talk over each other; afterwards NVDA says once where the focus is. If NVDA is running it
quits and restarts within a few seconds. His other add-ons and NVDA settings are not touched. Without the add-on
Pomoshnik works as before. Remove it in NVDA → Tools → Add-on Store.

## 4. Signing in to Gmail, Facebook and YouTube (once)

Pomoshnik uses its own separate **Brave** browser profile (with built-in ad blocking for YouTube and Facebook, stored
in `%LOCALAPPDATA%\Pomoshnik\brave-profile\`; if Brave is not installed, it automatically falls back to Google Chrome
with `chrome-profile\`). Sign in to his accounts there once:

1. Start menu → **«Помошник – најава на сајтови»** (Pomoshnik – sign in to sites), or the box at the end of setup.
2. Brave opens with Gmail, Facebook and YouTube tabs. Sign in to each with **his** accounts
   (tick "Stay signed in" when offered).
3. When you are done you **do not need to close Brave** – it is the same browser Pomoshnik uses.
   If Pomoshnik is already running, the tabs open in its Brave window.

If a site later asks to sign in again, Pomoshnik will say so – repeat these steps. Pomoshnik never types passwords.

**Upgrading from an older (Chrome) version:** Pomoshnik now uses Brave with a **new** profile (`brave-profile`
instead of `chrome-profile`), so the sign-ins from the old Chrome profile **no longer apply**. After the upgrade,
sign in to Gmail, Facebook and YouTube **once more** (the steps above). The last setup page then says so under
«ВАЖНО», and its box reads «…за ПОВТОРНА најава на сајтови…».

**Brave without extras:** setup switches off Brave Rewards, Wallet, VPN, Leo (AI), news on the new-tab page, Talk,
Playlist and Tor (Brave policies under `HKCU\Software\Policies\BraveSoftware\Brave`) so NVDA does not read
promos and buttons he does not need. This also applies to his own Brave, if he uses one; that is harmless, it only
removes those features (Brave's menu may say the browser is "managed by your organization"). Uninstalling removes
them. On YouTube, any ad that gets past Brave is muted and skipped by Pomoshnik, and his volume is restored after it.

Do not open that browser profile any other way (e.g. a copied shortcut); only use «Помошник – најава на сајтови».
Pomoshnik starts Brave itself when needed, and its tabs and music stay open even after «нов разговор».

## 4a. Gmail, Google Calendar and Google Drive through Claude (recommended, once)

Pomoshnik can read and send his email, read his calendar and his Google Drive files directly through Claude
(faster and more reliable than clicking through the Gmail website). For that, his Claude account must be
connected to his Google account:

1. On a computer, open **claude.ai** and sign in with **his** Claude account (the same one Claude Code is signed in with).
2. Open **Settings → Connectors** (`claude.ai/settings/connectors`).
3. For **Gmail**, **Google Calendar** and **Google Drive**: if they are not listed, click **"Browse connectors"** and
   add them; then click **"Connect"** next to each one, sign in with **his** Google account and allow access.
   A connector that still shows "Connect" is not connected yet.
4. Restart Pomoshnik (or the PC).
5. Start menu → **«Помошник – проверка»**: the line `INFO  Google connectors` should list "claude.ai Gmail",
   "claude.ai Google Calendar" and "claude.ai Google Drive" with `(connected)`. `(needs-auth)` means you still
   have to click "Connect" on claude.ai.

Pomoshnik uses only these three connectors; any other connectors on the account are not available to it.
Without them Pomoshnik still works and uses Gmail through the browser. Sending, replying to, forwarding and
deleting email, and changing the calendar or files, are always read back and confirmed first.

## 5. How he uses it

- Pomoshnik starts with Windows and says «Помошникот е подготвен. Држете го десниот Контрол и зборувајте.»
  NVDA must be running (start NVDA with **Ctrl+Alt+N**).
- **Hold Right Ctrl and speak**, then release. Rising tone = recording, falling tone = stopped.
- Pomoshnik says what it is doing and what happened. A longer task starts with one sentence of what it will do
  («Во ред, ќе ги барам документите во Faks …»). While it works it says when it starts something new («Ја читам
  страницата на Gmail.», at most once every 8 s), and after 20 s of silence what it is still doing. A soft tick plays
  for each step, a quiet pulse during silences. A rising final tone means it asked a question.
- **«докаде си»** (how far are you), **«што правиш»**, **«колку уште»**, **«дали уште работиш»** while it works: it says
  how long it has worked, what it is doing now and what it has done so far; the task goes on (not interrupted).
- **«помалку детали»** / **«тивко работи»** / **«не ми кажувај сè уште работам»** – less talk while working (quiet: only
  the first sentence and the answer); **«повеќе детали»** / **«кажувај ми што правиш»** / **«детално»** – every step;
  **«нормално»** – back to the default. **«исклучи ги потврдите»** / **«вклучи ги потврдите»** – whether it says what it
  will do at the start (the yes/no questions before sending or deleting stay). Also in the tray icon menu.
- Speaking anything else while it works stops the old task and starts the new one. Saying **«стоп»**, **«доста»**, **«откажи»**
  or **«прекини»** just stops it («Запрено.»).
- **Tap Right Ctrl** while it works – it stops («Запрено.»).
- **Tap Right Ctrl** while it is idle – it repeats the last thing it said.
- Say **«нов разговор»** ("new conversation") to start fresh (tabs and music stay). After 25 minutes of inactivity,
  Pomoshnik automatically starts a fresh conversation in the background to stay fast.
- **Universal tap-to-read mode:** for long emails, web articles, documents or long clipboard text, Pomoshnik splits the
  text into natural chunks. **Tap Right Ctrl** = next part, **double tap** = previous part, **hold Right Ctrl** to ask
  about the current part, and say **«излези»** ("exit") to leave reading mode.
- While Pomoshnik works and answers, NVDA is quiet (with the bridge add-on). **Any key** (except Ctrl) gives NVDA back
  at once; Pomoshnik then says nothing more, but the task carries on. **Ctrl** only stops the speech. If Pomoshnik
  stops responding, NVDA speaks again by itself after 5 seconds.
- Before sending, posting, deleting or paying, the program itself reads back exactly what will happen (e.g. recipient,
  subject and the full text) and asks «Да го направам?» with a distinct tone – he holds Right Ctrl and says
  **«да»** (yes) or **«не»** (no). With no answer within a minute, nothing is done.
- When a task takes a moment, Pomoshnik says at once what it is doing («Барам на интернет.» "searching the web",
  «Ја барам на YouTube.», «Ги проверувам пораките.»), so it is not silent while it waits.
- Weather: **«какво ќе биде времето утре?»** ("what will the weather be tomorrow?") – Pomoshnik checks the forecast
  itself (Open-Meteo, free) for his city (`city` in profile.json), else Skopje; another town can be named.
- Music: **«пушти Тоше Проески»** ("play Toše Proeski") – Pomoshnik finds and plays the song on YouTube in the
  background without ads via Brave (the browser window does not come to the front). **«друга»** ("another one") – the next result;
  **«паузирај»**, **«следна»**, **«погласно»**, **«што свири»** (pause, next, louder, what's playing) and so on.
- While he speaks and while Pomoshnik answers, other sound (music, video) is turned down and comes back afterwards.
  NVDA is never turned down. Setting `duckLevel` in `%APPDATA%\Pomoshnik\settings.json`: 0–100, default 15
  (percent of the original volume); 100 turns it off.
- Pomoshnik works in the background and does not take the window he is working in. Its Brave window comes to the front
  only when he asks («покажи ми», «дај ми контрола», «отвори Фејсбук»). His own everyday browser (Chrome, Brave, Edge,
  etc.) is a separate process and is never touched.
- **Instant commands (no Claude)** – only when said on their own, with nothing added:
  - **«отвори File Explorer»** / "open File Explorer" (or natural phrasing like **«сакам да ми го вклучиш File Explorer-от»**),
    **«отвори го калкулаторот»**, **«отвори бележник»**, **«отвори го Word-от»** (also Excel, PowerPoint, Chrome, Edge,
    Brave, Firefox, Viber, Skype, Teams, WhatsApp, Telegram, Zoom, Outlook, Spotify, VLC, Task Manager, Paint,
    **«отвори ги поставките»**, Control Panel), or the name of another Start Menu program;
  - **«колку е часот»** (time), **«кој ден е денес»** (date);
  - **«какво е времето»**, **«какво ќе биде времето утре»**, **«времето во Охрид»**, **«дали ќе врне утре»**;
  - **«каде сум»** ("where am I") – reports the active window, NVDA focus, and any active reader or playing music;
  - **«помош»** ("help") – short contextual spoken help;
  - **«што ми е копирано»** ("what's on my clipboard") – reads clipboard text aloud, or opens tap-to-read mode if long;
  - **voice & NVDA settings:** **«зборувај побрзо»** (speak faster), **«зборувај побавно»** (speak slower),
    **«подлабок глас»** (deeper voice), **«повисок глас»** (higher voice), **«истиот глас како NVDA»**,
    **«нека NVDA зборува побрзо / побавно / погласно / потивко»**, **«врати како што беше»** (undo last change),
    **«врати го стандардниот глас»** (reset voice);
  - while YouTube plays: **«пауза»**, **«пушти»**, **«следната песна»**, **«претходна песна»**, **«што свири»**,
    **«премотај напред»**, **«премотај назад»**, **«погласно»**, **«потивко»**;
  - **«доста»**, **«тишина»**, **«замолчи»**, **«стоп»** – silence at once.

  Anything else (e.g. «отвори го мејлот од Марија») goes to Claude as before. Turn off: `"fastCommands": false` in
  settings.json.
- **Fast speech recognition (realtime STT):** **on by default** (transcribes while he speaks; if anything fails,
  Pomoshnik falls back to standard recognition automatically). Can be toggled live from the tray icon menu or by voice.

## 5a. Facebook – three ways

1. **Pomoshnik reads (recommended):** he says **«читај ми го Фејсбук»** ("read me Facebook"). Pomoshnik reads the
   posts one at a time (who, when, the text; sponsored posts are skipped and mentioned). **Tap Right Ctrl** = next
   post, **double tap** = previous. Hold Ctrl and speak about the current post: «опиши ја сликата» (describe the
   picture), «прочитај ги коментарите» (read the comments), «лајкни» (like), «напиши коментар …» (comment; always
   read back and confirmed first). **«излези»** or **«доста со Фејсбук»** ends reader mode.
2. **On his own with NVDA:** **«отвори Фејсбук»** – Pomoshnik brings Facebook to the front in Brave and says
   «Фејсбук е отворен, ваш е.» ("Facebook is open, it's yours."). From there he uses it himself with NVDA.
3. **Phone:** the Facebook app on a phone with **TalkBack** (Android) or **VoiceOver** (iPhone) is often the easiest
   way to scroll for a long time. Turn on the screen reader in the phone's accessibility settings and sign in to
   Facebook. This is not part of Pomoshnik, but it complements it well.

If the fast reader stops working (Facebook changed its page), Pomoshnik says it will read the slower way. Fix for
the helper: the file `agent\readers\facebook.js` in the program folder (no reinstall needed); check with
`Pomoshnik.exe --test-reader`. YouTube works the same way: `agent\readers\youtube.js`.

## 5b. Contacts, facts about him, and who to call

Start menu → **«Помошник – контакти»** (contacts) and **«Помошник – податоци за него»** (about him), or from the
tray icon menu. This opens a simple, keyboard- and NVDA-accessible **Contacts & Profile** window
(«Помошник – Контакти и податоци») with two tabs (**«Контакти»** and **«Податоци за него»**) – no need to hand-edit
JSON (a **«Отвори JSON во Notepad»** button is still available if preferred). Changes apply at once with no restart.
Contacts and profile details can also be updated by voice (Pomoshnik always reads back and confirms contact and helper
changes).

- **Contacts** (`contacts.json`): name, nicknames, email, phone, note. Pomoshnik finds a person even when the name is
  pronounced or spelled differently (Марија / Marija, the nickname «Пецо»). If two names are similar, it asks which.
- **About him** (`profile.json`): name, city, favourite YouTube channels, radio/TV and notes.
- **Helper name and phone** (`helperName` and `helperPhone`, entered during setup or in the same Profile tab): who to
  call when something needs fixing. Error messages then end with, for example,
  «Јавете му се на Марко на 070 123 456 за да го поправи.» ("Call Marko on 070 123 456 to fix it."). When empty:
  «Контактирајте ги луѓето што ви го инсталираа Помошникот.» ("Contact the people who installed Pomoshnik for you.").

Both files are in `%APPDATA%\Pomoshnik` (or run `Pomoshnik.exe --edit-contacts` / `--edit-profile`). Pomoshnik finds and reads
his documents (PDF, Word, text) anywhere in his user folder (Documents, Desktop, Downloads, OneDrive, Pictures…) and on
other data drives, never in system or hidden folders: «најди го документот за договорот со Марко». After installation it
reads them in the background (up to about ten minutes on a full computer); searching already works meanwhile.

## 6. Troubleshooting

Start menu → **«Помошник – проверка»** (Pomoshnik – check). It prints one line per part
(`OK` or `FAIL`):

| Line | `FAIL` means | Fix |
|---|---|---|
| `claude` | Claude Code not found | Accept the repair offer, or run setup again |
| `claude logged in` | Claude not signed in | Accept the repair offer – sign in with **his** account |
| `node/npx`, `uvx`, `browser` | A program is missing (Brave or Chrome) | Accept the repair offer, or run setup again |
| `NVDA running` | NVDA is off | Start NVDA (Ctrl+Alt+N) and check again |
| `Windows Macedonian voice` (WARN) | No Macedonian Windows voice (only needed when NVDA is off) | Run setup again (click "Yes" when Windows asks) |
| `NVDA bridge add-on` (WARN) | `missing` = not installed; `disabled` = turned off in NVDA; `not connected` = NVDA not restarted yet | Run setup again, enable it in the Add-on Store, or restart NVDA (NVDA+Q, then Ctrl+Alt+N) |
| `ElevenLabs key` | No key stored | Answer «Д» (yes) to the new-key question |
| `agent files` | Damaged install | Run setup again |

The check window itself offers to repair problems and to enter a new ElevenLabs key.

Common cases:

- **«Не ве слушнав»** ("I didn't hear you") – hold Right Ctrl while speaking; check that the microphone is not muted.
- **A site asks to sign in** – see section 4.
- **ElevenLabs key changed/expired** – «Помошник – проверка» → new key.
- **Pomoshnik does not respond** – restart the PC (Pomoshnik starts automatically).
- **Remote help** – send the files in `%LOCALAPPDATA%\Pomoshnik\logs` (paste that into File Explorer's
  address bar) to whoever helps you. Operational logs are kept for 14 days; full transcripts are stored separately for
  only 3 days (for privacy).
- **Uninstall** – Settings → Apps → «Помошник» → Uninstall. It asks whether to also delete settings and site
  sign-ins; choose "No" if you will reinstall.

Privacy: recorded speech is sent to ElevenLabs for transcription and the text to Claude (Anthropic) under his
subscription. The ElevenLabs key is stored encrypted for his Windows account only.

## For developers: building the installer

```powershell
# needs the .NET 9 SDK and Inno Setup 6:
#   winget install -e --id JRSoftware.InnoSetup --silent --accept-package-agreements --accept-source-agreements
powershell -ExecutionPolicy Bypass -File installer\build.ps1            # -> dist\PomoshnikSetup.exe
powershell -ExecutionPolicy Bypass -File installer\build.ps1 -SkipApp   # compile without publishing the app
powershell -ExecutionPolicy Bypass -File installer\install-deps.ps1 -CheckOnly   # report only, changes nothing
```

`build.ps1` publishes `src\Pomoshnik` to `dist\app`, packs `nvda-addon\` into `dist\pomoshnikBridge.nvda-addon`, downloads the x64 `nvdaControllerClient.dll` of the
current NVDA release to `vendor\nvda\` (once), and compiles `installer\Pomoshnik.iss`.
Unattended install: `PomoshnikSetup.exe /SILENT /ElevenLabsKey=sk_... /HelperName=... /HelperPhone=... /City=...` (the console for dependencies still
appears, and the Claude login still needs a person).
