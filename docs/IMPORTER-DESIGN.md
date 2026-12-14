# Importer separato dal server API

Stato: fase 1 implementata (non ancora pubblicata sul server), fase 2 da fare.

## Obiettivo

Aggiornare o riavviare il server API non deve interrompere download e importazioni. Un riavvio
dell'importer non deve rifare gli episodi già pronti.

## Perché prima della fase 1 si ripartiva da capo

Il riavvio rimette in coda i job `Running`/`PostProcessing` (`DownloadWorker.ExecuteAsync`), ma in più:

- il download viene richiamato da zero: se l'originale di un episodio è già stato cancellato dopo la
  conversione, viene scaricato di nuovo;
- `MediaPipeline.ImportAsync` salva nel database **solo alla fine del ciclo**: con un pacchetto di 19
  episodi interrotto al diciottesimo, i 17 file sono in libreria ma non registrati;
- non c'è traccia di quali file del job sono già fatti;
- annullare o mettere in pausa durante la conversione non termina `ffmpeg`
  (`MediaPipeline.RunAsync` smette di aspettare ma non chiude il processo; dedotto dal codice, non provato).

## Decisioni prese

| Tema | Scelta |
|---|---|
| Database | Un solo SQLite, scritto da server e importer |
| Plugin, sessione Telegram, qBittorrent | Nell'importer; il server inoltra le richieste via HTTP interno |
| Upload e `_inbox` | Passano dalla coda dell'importer |
| Percorso | Due fasi: prima la ripresa per episodio, poi la separazione |

Con il database condiviso, **la coda resta la tabella `Downloads`** e RabbitMQ serve solo ad avvisare
l'importer che qualcosa è cambiato. Se RabbitMQ è fermo o un messaggio si perde non succede nulla: l'importer
rilegge comunque la tabella ogni 5 secondi. (Lo stesso risultato si otterrebbe senza RabbitMQ: è un
contenitore in più che qui fa solo da campanello.)

---

## Fase 1 — ripresa per episodio (nel server attuale)

### Checkpoint del job

`/data/work/<jobId>/checkpoint.json`, riscritto in modo atomico (file temporaneo + rinomina):

```json
{
  "version": 1,
  "seriesId": 12,
  "files": [
    { "source": "…/ep01.mkv", "number": 1, "converted": "…/ep01.remux.mp4", "target": "Serie/Serie - E01.mp4", "done": true, "episodeId": 412 },
    { "source": "…/ep02.mkv", "number": 2, "done": false }
  ]
}
```

- Se il checkpoint c'è e nessun file ancora da importare è sparito, alla ripresa il provider **non viene
  richiamato**.
- Per ogni file, in quest'ordine: sottotitoli → conversione → scrittura di `converted` e `target` nel
  checkpoint → spostamento in libreria → registrazione **subito** nel database → `done` → solo ora si cancella
  l'originale.
- Alla ripresa: `done` si salta; con `target` scritto si completano spostamento e registrazione senza
  riconvertire.
- Un download che `ffmpeg` rifiuta viene cancellato, così «Riprova» lo scarica di nuovo. Gli originali di
  upload e `_inbox` non vengono mai cancellati per questo.
- La registrazione è idempotente (cerca per serie e numero prima di inserire).
- Effetto in più: gli episodi compaiono in libreria uno alla volta.

### Altre correzioni della fase 1

- `ffmpeg` e `ffprobe` vengono terminati (con i figli) quando il job è annullato, messo in pausa o il
  processo si chiude; allo spegnimento il worker aspetta che i job si siano fermati.
- La cartella di lavoro di un job **fallito** resta finché non si rimuovono i completati (o 7 giorni), così
  «Riprova» riparte dagli episodi mancanti. Annullare la cancella come ora.

---

## Fase 2 — importer separato

### Confini

```
app ──HTTP──> server API ──HTTP interno──> importer ──> Telegram, plugin, qBittorrent, fonti
                  │   └──── RabbitMQ (avvisi) ────>│
                  └────────── SQLite /data ────────┘
                              /media
```

| Server API | Importer |
|---|---|
| Autenticazione, libreria, streaming, tracker | Scheduler e coda (`DownloadWorker`) |
| Creazione dei job (download, riparazione, sottotitoli, upload, inbox) | Download, conversione, sottotitoli, riparazione |
| Modifiche manuali alla libreria | Registrazione degli episodi importati |
| Migrazioni dello schema | `PluginHost`, `TelegramService`, fonti, qBittorrent |
| Estrazione audio per il web (al volo) | `SubtitleBackfill` |

### Codice: un progetto, due ruoli

Proposta: stesso progetto e stesso Dockerfile, ruolo scelto con `AnimeRoll__Role=api|importer`.
`Program.cs` registra i servizi e le rotte del ruolo. Nessun file cambia cartella, quindi le fonti locali
git-ignorate e la suddivisione in repo pubbliche restano come sono.

Le due immagini hanno **nomi diversi** (`animeroll-server`, `animeroll-importer`): ricostruire il server non
tocca l'importer in esecuzione.

Alternativa più pulita ma più costosa: tre progetti (`Core`, `Server.Api`, `Importer`). Comporta spostare la
cartella delle fonti locali (aggiornando `.gitignore` **prima** dello spostamento) e lo script delle repo
pubbliche. Si può fare in un secondo momento senza cambiare il resto del design.

### Chi scrive cosa nel database

| Tabella / colonna | Server | Importer |
|---|---|---|
| `Downloads`: nuova riga, cancellazione dei completati | ✔ | |
| `Priority`, `Control` (nuova: nessuna / pausa / annulla / rimetti in coda) | ✔ | azzera `Control` |
| `Status`, `Progress`, `Message`, `EpisodeId`, `FinishedAt` | solo sui job **non in esecuzione** | ✔ |
| `Series`, `Episodes` | modifiche manuali | importazione |
| `TelegramChannels` | | ✔ |
| Utenti, visioni, parole di ricerca | ✔ | |
| Schema | ✔ | sola lettura |

Regole:

- `journal_mode=WAL` impostato esplicitamente. Vale perché i due contenitori girano sulla stessa macchina e
  `/data` è un disco locale: mai su una condivisione di rete.
- Cambi di stato sempre condizionati (`UPDATE … WHERE Status = …`). L'importer prende un job solo se è ancora
  `Queued`; il server mette in pausa un job in coda solo se è ancora in coda.
- Transazioni brevi: AniList, `ffmpeg` e spostamenti di file fuori dalla transazione. «Trova o crea la serie»
  dentro una transazione immediata, perché il lock in memoria (`SeriesLock`) non vale tra due processi.
- La serie va riletta alla registrazione di **ogni** episodio: nel frattempo può essere stata rinominata,
  spostata o cancellata dalle app.
- Riparazione: prima di sostituire il file, controllare che dimensione e data siano quelle dell'inizio.
- La cache AniList su disco ora ha due scrittori: scrittura con file temporaneo + rinomina.
- **Solo migrazioni additive** (colonne con default, stati aggiunti in fondo all'enum): un importer non ancora
  aggiornato deve continuare a funzionare. Il server segna la versione in `PRAGMA user_version`; l'importer
  aspetta finché non è almeno quella che gli serve.
- Un lock su file (`/data/importer.lock`) impedisce di avere due importer attivi.

### Messaggi RabbitMQ

Exchange `animeroll` (direct), coda `importer` non persistente. Libreria `RabbitMQ.Client`.

| Routing key | Contenuto | Effetto |
|---|---|---|
| `queue.changed` | `{ jobId? }` | L'importer rilegge `Downloads` subito |
| `settings.changed` | `{}` | Rilegge `queue-settings.json` |

Il server pubblica dopo aver salvato; se la pubblicazione fallisce lo registra nel log e va avanti.

| Azione | Come passa |
|---|---|
| Nuovo job | riga `Queued` + `queue.changed` |
| Pausa / annulla, job in esecuzione | `Control` + `queue.changed`; l'importer ferma e scrive lo stato |
| Pausa / annulla, job in attesa | `UPDATE` condizionato dal server; l'importer pulisce la cartella |
| Riprendi / riprova | stato `Queued`, `Control` azzerato |
| Priorità, «avvia subito» | `Priority`; l'importer decide quale job cede il posto |
| Avanzamento | l'importer scrive nel database ogni 2 s; le app lo leggono da `/api/downloads` come ora |

L'avanzamento non passa da RabbitMQ: il server dovrebbe solo ricopiarlo nel database.

### HTTP interno

L'importer ascolta sulla rete Docker (porta non pubblicata) e accetta solo richieste con
`X-Internal-Key` (variabile in `.env`).

- Inoltrati dopo il controllo del token: `/api/sources/*` (tranne `keywords`), `/api/telegram/*`,
  `/api/plugins`.
- Usati dal server per: controllare una richiesta di download prima di accodarla, l'elenco episodi per
  «Aggiorna sottotitoli», i nomi degli episodi presi da una fonte.
- Importer fermo → `503` con «Importazione non disponibile sul server». Libreria e riproduzione funzionano.

### Upload e `_inbox`

- `POST /api/library/upload`: il file va in `/data/work/<jobId>/`, job `Source = "upload"`, risposta `202`.
  Il client web ignora già il contenuto della risposta.
- `POST /api/library/scan-inbox`: un job `inbox` per cartella, senza doppioni se ce n'è già uno attivo. Gli
  originali restano in `_inbox` finché l'episodio non è registrato; le conversioni si scrivono nella cartella
  di lavoro. Risposta `{ "imported": n, "queued": n }`: le app iOS e tvOS attuali continuano a funzionare,
  ma il testo «Importati n episodi» va cambiato in «Importazione avviata».

### Volumi e Compose

| Volume | Server | Importer | qBittorrent |
|---|---|---|---|
| `/data` | ✔ | ✔ | |
| `/media` | ✔ | ✔ | |
| `/downloads` | | ✔ | ✔ |
| `/plugins` | | ✔ | |

Stessi percorsi e stesso `PUID`/`PGID` di oggi: nessun file da spostare.

- Nuovo servizio `rabbitmq` (`rabbitmq:4-alpine`), senza porte pubblicate e senza volume (i messaggi si
  possono perdere), credenziali in `.env`.
- `importer`: nessuna porta pubblicata; `cpu_shares` più basso del server, così `ffmpeg` non rallenta le app.
- `depends_on: qbittorrent` (file di override locale) passa dal server all'importer.
- Il server **non** dipende dall'importer.

### Riavvio e aggiornamento dell'importer

- All'avvio: i job `Running`/`PostProcessing` tornano `Queued` (lo fa l'importer, non più il server) e
  riprendono dal checkpoint. Le cartelle di job che non esistono più vengono rimosse.
- Si perde al massimo la conversione del file in corso: `ffmpeg` non riprende a metà episodio.
- Per non perdere nemmeno quella: `POST /internal/drain` → niente nuovi job, finisce il file corrente, resta
  fermo. Lo script di aggiornamento aspetta che sia inattivo, poi ricrea il contenitore.

### Aggiornare il server

Aggiornamento normale, anche con importazioni in corso:

```bash
docker compose build animeroll && docker compose up -d --no-deps animeroll
```

Aggiornamento dell'importer (dopo il drain):

```bash
docker compose build importer && docker compose up -d --no-deps importer
```

### Migrazione dalla coda attuale

La tabella resta la stessa, quindi non c'è nulla da convertire.

1. Aspettare che nessun job sia in esecuzione (o mettere tutto in pausa).
2. Backup del database (`sqlite3 .backup`) e dei sorgenti.
3. Costruire le due immagini, aggiungere in `.env` la chiave interna e le credenziali RabbitMQ.
4. `docker compose up -d`: il server aggiunge `Control` e `user_version`, l'importer prende la coda.
5. Controllare `/health`, la ricerca in una fonte, un download di prova, un riavvio del solo server durante
   una conversione.

Ritorno indietro: fermare `importer` e `rabbitmq`, ripristinare l'immagine precedente del server. Le colonne
nuove vengono ignorate. **Mai** tenere insieme il server vecchio (che ha il suo scheduler) e l'importer.

## Verifiche

| Caso | Atteso |
|---|---|
| Riavvio dell'importer a metà di un pacchetto | Nessun nuovo download; riparte dal file interrotto |
| Riavvio nella finestra tra spostamento e registrazione | Episodio registrato, nessuna riconversione |
| Riavvio del server durante una conversione | `ffmpeg` continua; avanzamento visibile al ritorno |
| RabbitMQ fermo | Tutto funziona con al più 5 s di ritardo |
| Pausa / annulla durante la conversione | Nessun processo `ffmpeg` rimasto |
| Serie cancellata o rinominata durante l'importazione | Nessun errore di database, nessun file orfano |
| Importer fermo | Libreria e riproduzione ok; fonti con `503` |

## Ordine dei lavori

1. Fase 1: processi `ffmpeg` terminati correttamente; checkpoint e registrazione per episodio.
2. `Control`, cambi di stato condizionati, `user_version`, WAL.
3. Ruoli `api`/`importer`, HTTP interno, spostamento delle rotte delle fonti.
4. RabbitMQ.
5. Upload e `_inbox` in coda, testi nei client.
6. Compose, drain, note di aggiornamento (anche `PLUGINS.md`: le impostazioni dei plugin servono all'importer).
