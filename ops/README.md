# Ops

Three cron scripts, installed on the server at `/opt/attendanceqr/ops/`, plus `alert.sh` (used by
the watchdog, not scheduled) and `build-landing.sh`, which runs on deploy rather than on a schedule.

## backup.sh — nightly, 03:15

Dumps Postgres, checks the dump is real (size + gzip integrity), uploads it to Cloudflare R2 under
`db-backups/`, prunes local copies after 7 days and remote ones after 90.

Before this existed the only copies were two hand-made dumps on the same disk as the database — a
second copy of the same single point of failure. The database is ~11 MB, so nothing here is clever:
dump, verify, ship, prune.

**Done 2026-08-11.** Backups now go to bucket `qrlog-backups` in the *domain* account
(`bb45c8206dd50205e11924f4b66953d0`), with a token scoped to that bucket alone — a different
Cloudflare account from the one holding the photos, which is stronger than the same-account split
originally planned: even losing the whole photo account leaves the restore points intact.

The 112 historical dumps were copied across (verified by name, size and `gzip -t` on all 112) and then
**deleted from the photo bucket**. That last step closed the part that mattered most and was not in
the original framing: the app's own R2 key could *read* those dumps. A dump is the entire database —
every employee, phone number, salary and PIN hash — so anyone who compromised the application could
have taken the lot by downloading one file, without touching Postgres at all.

Proven end to end on the same day: a backup was pulled from the new bucket, restored into a scratch
database, and checked (132 employees, 2 070 attendance records, 4 tenants), then dropped.

The original instructions, kept because they are what to repeat if this ever has to be redone:

**Give it its own bucket and its own token — 5 minutes, do this once.** The backups went into the
same bucket as the check-in selfies, using the credentials the running app holds. A backup exists for
the case where the app is compromised, so keeping it behind the app's own key defeats the point —
and this box has already had one intrusion (2026-07-10), where those keys sat in the container's
environment.

1. Cloudflare → R2 → **Create bucket** → `qrlog-backups`
2. R2 → **Manage API tokens** → Create token → Object Read & Write, **scoped to that bucket only**
3. Add to `/opt/attendanceqr/.env` (no compose entry — this is a shell script):

       Backup__R2__AccessKey=...
       Backup__R2__SecretKey=...
       Backup__R2__BucketName=qrlog-backups

4. `ops/backup.sh` → the nightly log should no longer print the WARNING

Until then it keeps working with the app's credentials and warns every night, in the log and through
`alert.sh`. It deliberately does not refuse: an unseparated backup is a weaker backup, no backup at
all is a lost company.

## Where things actually live — TWO Cloudflare accounts

Written down because it cost an afternoon to rediscover: the domain and the storage are in
**different Cloudflare accounts**, and nothing in the dashboard tells you that. Someone looking for
the photos logs in, sees `qrlog.az`, opens R2, is offered "Get started with R2", and reasonably
concludes the bucket was never created.

| What | Where |
|---|---|
| `qrlog.az` DNS (nameservers `sage`/`courtney.ns.cloudflare.com`) | account **A** — the one you log into normally |
| R2 bucket `attendance-photos` — every selfie, every face baseline, and (today) the DB backups | account **B**, id `e2c22f9a7a16e3485fa8e3156dd053ba` |

The account id is not hidden — it is the first label of the S3 endpoint in `.env`
(`<account-id>.r2.cloudflarestorage.com`), and `dash.cloudflare.com/<account-id>` jumps straight to
it. That is the fastest way to answer "which account is this?" for any Cloudflare resource.

What is in the bucket, as of 2026-08-11:

    checkins/     2 215 objects   60 MB   daily check-in selfies (pruned by PhotoCleanupJob)
    reference/      142 objects  5.9 MB   face-match baselines — NEVER pruned
    db-backups/     112 objects   64 MB   nightly dumps

**The separation is accidental, not designed** — but for the backups it is an advantage, which is why
`qrlog-backups` goes in account A rather than beside the photos: an attacker who takes the whole
photo account still cannot reach the restore points.

**Custody was the question that mattered, and it is settled: both accounts belong to the company**
(confirmed 2026-08-11). Employee face photographs are biometric data and qrlog.az/mexfilik/ names the
employer as the data controller, so a contractor-owned bucket would have meant migrating 2 357
objects off someone else's account. It does not. The photos stay where they are — moving them would
touch the face-match baselines on a live system to buy nothing but tidiness.

What the split does still cost is memory. Keep **both** account ids somewhere findable, put a
recovery address the company controls (info@qrlog.az, which now has MX) on both, and enable 2FA on
both — the failure this section exists to prevent is not an attacker, it is nobody being able to find
the account that holds 114 people's faces.

## restore-test.sh — weekly, Sunday 04:00

Restores the newest dump into a throwaway database beside the live one and checks that Employees,
AttendanceRecords and Tenants actually came back with rows, then drops it. Never touches production.

An untested backup is a belief. This is the difference between having backups and finding out.

## watchdog.sh — every minute

Checks the containers first — starts one that has stopped, and reports one that Docker keeps
restarting (a crash loop) at once, without "starting" it — then `/health` (which touches the database,
so a running process with unreachable Postgres counts as down). Warns at 85% disk, and if no backup has
appeared in 48 hours — the nightly job failing silently is the likeliest way to lose the safety net. And
watches what fails without stopping anybody: face matching, photo uploads, the API's own 500s, and
summary rebuilds the backend gave up on. And scans the database did not confirm, COMMITs slower than a
second and scans answered «busy» (503), counted from the `SCAN …` lines `ScanUnitOfWork` writes — a scan
not confirmed is looked up by its `scanId` in `ProcessedScans` (26.12.2026).

**It restarts the backend only when waiting is worse.** A restart wipes what the backend holds in
memory (login lockouts, the face-match and summary-rebuild queues) and takes the API away for its
~20 s startup — longer than Caddy's 8 s retry — so in a scan peak a restart is itself an outage. It
used to follow one failed probe, then three probes in ten seconds. Now each run makes up to **3 probes,
5 s apart** (10 s timeout each), every kind of failure keeps **its own streak** across runs, and nothing
is decided before a failure has lasted **a minute**; one answer in time clears every streak, but the
API's all-clear (✅) comes only after **3 minutes** of answers — until then a relapse is the same alarm,
not a new one, so a backend silent two runs out of three is one message, not forty an hour. The probe
asks this server's own Caddy (`--resolve api.qrlog.az:443:127.0.0.1` — same certificate, same SNI), so
a refused connection can only be that Caddy.

| The probes see, for a minute | Outside the peaks | Scan peaks: 07:00–09:30, 17:00–19:00 Asia/Baku |
|---|---|---|
| **down** — a 5xx from the backend's side: Caddy's 502, a 500, `/health`'s 503 while the database is healthy | restart | restart — it answers nobody, nothing more to lose |
| **no answer** — timeouts (502s mixed in count too), container running | restart | alert; restart once it has lasted **4 min** |
| `/health`'s **503 while the database container is down, starting or unhealthy** | the database is started, or a human is called; no backend restart | the same |
| **Caddy refuses, cuts or stalls the connection** (curl 7, 52, 56, or a timeout before the TLS handshake finished) | a stopped Caddy is started, a running one reported; no backend restart | the same |
| **other** — TLS, a 4xx | alert, no restart | alert, no restart |
| a container not running | started at once | started at once |
| a container Docker keeps restarting (crash loop) | alert at once, left alone | alert at once, left alone |

Four minutes is the owner's decision (05.12.2026): a busy spell or a held lock clears within that, while
four minutes of no answer at 08:00 means nobody is clocking in anyway and the restart's ~20 s is the
smaller cost. Never a restart: within **15 min** of its own last one (it alerts "needs a human" instead —
failing again that soon is not something a restart fixes, and another would only empty the queues
again); for a backend that started less than **3 min** ago (starting, not stuck — the same wait
`deploy-prod.sh` gives it; if the API stays down while it keeps starting over, that is reported as a
crash loop); during a deploy. A server that cannot tell Baku time treats every hour as a peak.

**How long that really takes.** Runs start every minute, the outage can begin just after one, and a
run decides only at the end of its three probes (34–40 s in), on what has failed for long enough by
then. So from the moment the backend stops answering to the restart:

| The backend… | Restarted after |
|---|---|
| answers nothing, outside the peaks | ~1 min 40 s – 2 min 40 s |
| answers nothing, in a scan peak | ~4 min 40 s – 5 min 40 s |
| answers only 5xx, at any hour | ~1 min 35 s – 2 min 35 s |

and then about 50 s more until it answers again: the stop grace, and the ~20 s start.

A restart is `docker restart` — SIGTERM, then 35 s (the backend's `stop_grace_period`, past .NET's own
30 s shutdown timeout) to finish what it is doing — never a kill or a removal. The cooldown starts only
once the restart went through: a restart
command that fails is reported as such, and the next run tries again. Every restart is reported, helped
or not; after one it waits up to ~2 min for `/health` before reporting "STILL DOWN".

**It does not hang.** Every docker call has a time limit (inspect and start 30 s, restart 120 s, logs and
exec 60 s); one that runs out is reported ("docker is not answering"), and the rest of that run leaves
docker alone. A run that finds the lock held for **10 min** says so to a human — a stuck run used to
switch monitoring off without a word.

**What only the database knows** — asked at most every 5 minutes, counts only, never a name or an id:

- face matching: of the check-ins whose face was actually compared in the last hour (by the selfie's
  upload time), at least 5 and half or more `Error` → «Üz tanıma işləmir: son 1 saatda N yoxlamanın M-i
  xəta verib (AWS açarı/kredit?)»; cleared below a fifth. Production's Rekognition once failed for 8
  days with nobody told.
- summary rebuilds past their 50th attempt → «N keçmiş günün xülasəsi yenidən hesablana bilmir — admin
  paneldə «Günləri yenidən hesabla» lazımdır»; cleared when none is left.
- once a day, at the first check after 10:00 Baku, an ℹ️ line: «AWS üz tanıma: dünən N müqayisə ≈ $X»
  ($0.001 a comparison).

The queries run under Postgres' own limits (20 s a statement, 5 s for a lock, 10 s to connect), so a
slow one ends inside the database container instead of holding a connection there. A check that
fails — psql's reason goes to `watchdog.log` — is retried every 5 minutes, and after **an hour** of
failing it is an alarm of its own ("database checks … have failed"), cleared by the first that works:
a migration that renames a column must not make them silently blind.

The thresholds are seconds and minutes, not runs; streaks assume runs at most 5 minutes apart
(`new-server/cron.attendanceqr.template` runs it every minute). `flock` keeps one run at a time (where
`flock` is missing the run goes ahead and says so in the log). State: `backups/watchdog-state/`. Tests:
`bash ops/tests/watchdog.test.sh`, also run by CI.

Everything it finds is **sent to a human** via `alert.sh`. It used to write to
`backups/watchdog.log` and stop there, which made it a detector with nobody on the other end — the
same silent-failure mode it was written to catch in the backup job.

**It cannot tell you the machine is down.** Nothing running on the machine can. See below.

## alert.sh — where the watchdog's findings go

Sends one line to Telegram or to a generic webhook. Configure **one** of these in
`/opt/attendanceqr/.env` (no compose entry needed — this is a shell script, not a container, so it
reads the file directly):

    ALERT_TELEGRAM_TOKEN=123456:AA...      # from @BotFather
    ALERT_TELEGRAM_CHAT=-1001234567890     # the group id the bot was added to

    # ...or anything that speaks {"text": "..."} — Slack, Discord (+/slack), Mattermost, n8n:
    ALERT_WEBHOOK_URL=https://...

Test the wiring in one command, rather than by breaking something:

    ops/alert.sh "test"

With neither set it is a **no-op that says so in the log** — an unconfigured alert channel must
never be able to make the watchdog itself fail.

The bot token and the webhook URL are secrets, so they reach curl as config on stdin (`-K -`), never
among its arguments, which every user of the server can read in `ps`. Alarms start with 🔴, all-clears
with ✅, the daily report with ℹ️.

**Repetition is throttled.** A fault alerts on first sighting, then at most every 6 hours while it
persists (`ALERT_REPEAT_HOURS`), and sends a ✅ line when it clears. Alerting every run would be 288
messages a day for one broken container, and a channel people mute is worse than no channel.

## External uptime alerting — 3 minutes, do this once

The watchdog covers "a container broke". It cannot cover "the server is off", because it is on the
server. For that, point any external checker at the health endpoint:

1. Sign up at https://uptimerobot.com (free tier is enough)
2. Add Monitor → HTTP(s)
3. URL: `https://api.qrlog.az/health`
4. Interval: 5 minutes
5. Alert contact: email + phone

It will then tell you the API is down before a customer does — which is the entire point.

## build-landing.sh — on deploy, not on a timer

Builds `landing/` (the qrlog.az marketing site) inside `node:22-alpine` and syncs the output into
`landing-dist/`, which Caddy bind-mounts as `/srv/qrlog`. The VM needs no Node installed.

The site is static, so it is the one part of the stack that compose does **not** rebuild — without
this script `qrlog.az` keeps serving whatever was in `landing-dist` the last time somebody ran it.
Run it on its own whenever the marketing copy changes — it touches nothing else, so it needs none
of the release ceremony the app does:

    cd /opt/attendanceqr && git pull && bash ops/build-landing.sh

That pull also moves the checkout past the app version that is running. Automated releases
([CLOUD-DEPLOY.md](CLOUD-DEPLOY.md)) accept that only while the pull brought nothing but `landing/`
changes; if it brought app changes too, deploy them by hand (`sudo ops/deploy-prod.sh`) first.

If the Caddyfile changed in the same pull, `caddy reload` will NOT pick it up — the file is
bind-mounted, and git replaces its inode on pull, so anything run inside the container (validate
included) still reads the OLD file. Validate the new file from the host with a throwaway container,
then force-recreate — and validate first, because an invalid config takes every host behind this
Caddy down together, the neighbour projects included:

    docker run --rm -v /opt/attendanceqr/Caddyfile:/etc/caddy/Caddyfile:ro \
      caddy:2-alpine caddy validate --config /etc/caddy/Caddyfile \
      && docker compose -f docker-compose.prod.yml up -d --force-recreate caddy

(`ops/deploy-prod.sh` now does exactly this on its own when it sees the Caddyfile changed; the
commands above are for a Caddyfile-only change shipped outside a deploy.)

It writes to a temp directory first and refuses to publish a build with no `index.html`, so a broken
build leaves the live site alone. It touches nothing but `landing-dist/` — never the app, the API or
the database.

## Logs

    /opt/attendanceqr/backups/backup.log
    /opt/attendanceqr/backups/restore-test.log
    /opt/attendanceqr/backups/watchdog.log
    /var/log/qrlog/containers/    the containers' own logs, as each deploy replaced them

Docker deletes a container's log with the container, and every deploy recreates the backend — on
05.12.2026 that took the log of two morning 500s with it. So `deploy-prod.sh` copies the outgoing
containers' logs out first: backend and frontend before it starts the release (and again before a
rollback replaces the failed release), caddy before a Caddyfile change recreates it, the database only
when compose would recreate it too — the release changes its compose config, or its tag now names a
newer image than the one it runs; deploys do not recreate it otherwise. One gzip each, with Docker's
timestamps, named `<container>-<UTC time>-<commit they ran>.log.gz`; directory 0700, files 0600,
root's. Kept 30 days and at most 1 GB in all (the newest always) — the deploy prunes, and so does the
weekly `prune.sh`, first and whatever docker does. Under 2 GB free where the logs go, the deploy leaves
them and says so; it touches the watchdog's marker before each log, so a long pass never outlasts the
watchdog's 20-minute stand-down. A log that cannot be archived is said so in the deploy's output and
never fails the deploy. After a failed deploy, the failed release's log is here, not in `docker logs`:

    zcat /var/log/qrlog/containers/attendanceqr-backend-1-*-<commit>.log.gz | less

Docker itself keeps at most 5 × 20 MB of backend, frontend and caddy's current log (`logging:` in
`docker-compose.prod.yml`).

## Restoring for real

    gunzip -c backups/attendanceqr_YYYYMMDD_HHMMSS.sql.gz \
      | docker exec -i attendanceqr-db-1 psql -U attendanceqr -d attendanceqr

The dumps are taken with `--clean --if-exists`, so this replaces the current contents. Stop the
backend first unless you intend it to be writing during the restore.

---

# Staging — test.qrlog.az

Same code, its own database, on the same machine as production. Until it existed, every change went
straight to the system people use to record that they came to work.

## The boundary (SEC-002)

Staging runs on the PRODUCTION host, started by root from cron. Whoever can push to `staging` decides
what code runs there — and, until SEC-002, also decided the compose file that root ran, which is the same
as root on this host: production's `.env`, its database, every other project on the box. Now the branch
supplies code and nothing else:

| What decides it | Where it comes from |
|---|---|
| The code that is built | the `staging` branch (the clone at `/opt/qrlog-staging`) |
| Containers, networks, mounts, privileges, ceilings | `docker-compose.staging.yml` + `docker-compose.limits.staging.yml` from the production checkout `/opt/attendanceqr` — they change only through `main` and a production release |
| Staging's secrets | `/opt/attendanceqr/.env.staging` (root, 600) — never in the clone, never in git |
| The deploy itself | `/opt/attendanceqr/ops/staging-autodeploy.sh` and `ops/staging-compose-guard.py`, the production checkout's copies — the cron line must never run the clone's |

`ops/staging-autodeploy.sh` refuses — logs and alerts once, and leaves staging on what is running — a push
whose compose files differ from the pinned ones, that tracks a symlink or an `.env.staging`, a missing or
linked env file, and any configuration `ops/staging-compose-guard.py` rejects: host mounts, the Docker
socket, host namespaces, devices, added capabilities, privileged mode, published ports, production's
network, volumes or names (aliases or hostnames on the shared network, a branch build tagged with another
image), a branch-built service without no-new-privileges, a service without ceilings — the guard is an
allowlist, so an unknown Compose option is refused too. The running staging containers have no-new-privileges
and no CAP_NET_RAW.

Staging's own network is `qrlog-staging_edge`, shared only with Caddy; the autodeploy creates it when it is
missing and attaches Caddy on every run (a recreated Caddy drops the attachment). Every run also checks — by
Compose's project label, not by name — that only Caddy and staging are on that network, only staging on
staging's own `qrlog-staging_default`, and no staging container on production's `attendanceqr_default`; it
alerts once when that changes, and deploys nothing while it does not hold (Docker not answering counts as
not holding).

Nothing is built during the scan peaks (07:30–09:30, 17:00–19:00 Asia/Baku); a push made then deploys
right after. A build is cut off after 45 minutes and a fetch after 5.

Who may push to `staging` is GitHub's to decide, and it should be few people: the branch's code still runs
on this host. `docs/github/staging-ruleset.json` lets only the repository admin update it (Settings → Rules →
Rulesets → Import a ruleset); everybody else pushes their own branch and asks for it to be merged.

What it is tested by, in CI:
- `ops/tests/staging-compose-guard.test.py`: the guard's rules, one case per refusal.
- `ops/tests/staging-autodeploy.test.sh`: every refusal path of the script, in a sandbox with a stand-in
  docker.
- `ops/tests/staging-isolation.test.sh`: staging started from the pinned files with the script's flags, on
  real Docker, next to a stand-in production network with a database (`db`) and a `backend`. It plants a
  `.env` (naming production's project, carrying a canary) and every override-file name in the project
  directory and shows none of them reaches the configuration. Checked from inside the containers and Docker's
  record of them:
  - the stand-in database is unreachable by name and by address;
  - on staging's edge, no production name answers;
  - no planted or production canary is in staging's environment;
  - no Docker socket or `DOCKER_HOST`;
  - not privileged, no added capabilities, no devices, no host mounts or namespaces, nothing published;
  - no-new-privileges and no NET_RAW in force.
  The guard must refuse 16 bad overlays rendered by the real Compose.

What these tests do NOT show: a stand-in is not the real host. The Docker daemon has no TCP port to probe
on a CI runner, and the build step is not exercised. The read-only server check covers the real host.

What it does NOT remove — known, and planned separately:
- **The kernel and the daemon.** Staging shares them with production: a container escape (a kernel, runc or
  BuildKit vulnerability) would still reach production.
- **The build.** It is the branch's code too. A Dockerfile runs on this host's daemon with none of the
  containers' hardening and no resource ceiling, and the daemon's builder can read every image on this host
  (other projects' images included).
- **The same user id.** Staging's and production's backends run as the same host user id, so per-user kernel
  limits are shared.

Only staging on its own machine, or a rootless Docker of its own with its own builder, removes these.

- **The root of trust is now `main`.** The pinned files come from it, and `main` takes a pull request with 0
  approvals. A change to `ops/`, the compose files, the `Caddyfile` or `.github/` should need the owner's
  review: `.github/CODEOWNERS` names the owner for those paths, and the `main` ruleset must require code-owner
  review for it to bind.

## How it is reached

`test.qrlog.az` and `api-test.qrlog.az` are two blocks in the repository's `Caddyfile`, pointing at the
`stg-frontend` / `stg-backend` names on `qrlog-staging_edge`.

They belong in git, and the reason is not tidiness. They previously existed only as a hand edit of
the file on the server, so recreating the Caddy container for an unrelated change was enough to take
staging off the internet — with the staging deploy still logging "deployed" every time, because
building and starting had in fact worked. Nothing reported a problem until someone tried the URL.

## Deploying to staging

Push to the `staging` branch; within a couple of minutes it is on https://test.qrlog.az (outside the scan
peaks). The log is `/opt/attendanceqr/backups/staging-deploy.log`; a refusal also arrives on the alert
channel. Log in with the seeded admin from `.env.staging` (`TenantSeed__AdminPhone` / `TenantSeed__AdminPin`).

A change to staging's compose files goes to `main` like any other change, reaches the production checkout
with the next production release, and is then merged into `staging` — until both carry the same files,
staging refuses every push. Never `docker compose … up` for staging by hand, and never in the production
checkout: a `git pull` there moves production's files without a release.

### Once, on the server, when this lands (root, outside the scan peaks)

0. First, look for traces of the old route. Until now a push to `staging` meant root on this host. Run the
   read-only server check (`SEC-002_SERVER_YOXLAMA.sh`, kept with the owner's documents). It covers:
   - every container with host access;
   - the commits staging deployed, checked against the branch's history (a force-pushed one stands out);
   - root's cron and timers;
   - SSH keys;
   - recently changed setuid files.
   If anything is unexplained, stop here: production's secrets are rotated before anything else.
1. Release the commit that brings this through the release helper, as usual — it updates the production
   checkout, which is where staging's deploy now reads everything from. From now until step 5 every staging
   push is refused (with an alert): staging is never less isolated than before.
2. Move staging's secrets out of the clone — but only if the clone's file is a plain file, never a link
   (`install` would copy whatever a link points at):

       f=/opt/qrlog-staging/.env.staging
       [ -f "$f" ] && [ ! -L "$f" ] && install -m 600 -o root -g root "$f" /opt/attendanceqr/.env.staging

   The old copy in the clone is removed by the next deploy's `git clean`. Then give staging new JWT and QR
   secrets (anything a staging push could read before). Its database password must stay, or be changed with
   `ALTER ROLE` in `stg-db` at the same time. If any key matched production's (the server check compares them
   without printing), production's own value is rotated too.
3. The cron line must run the production checkout's script. `grep -n staging-autodeploy /etc/cron.d/*` and
   `crontab -l` must show `/opt/attendanceqr/ops/staging-autodeploy.sh` and nothing under `/opt/qrlog-staging`.
   Fix it in the cron file if not, and check `systemctl list-timers` for any other staging job.
4. Remove `/etc/cron.d/qrlog-staging-edge` (it re-attached Caddy; the autodeploy does that now).
5. Merge `main` into `staging`, so both carry the same compose files. The two branches changed
   `docker-compose.staging.yml` differently, so the merge conflicts there: take main's copies, byte for byte
   (`git checkout origin/main -- docker-compose.staging.yml docker-compose.limits.staging.yml`). Any other
   resolution makes every push be refused. The next run deploys it.
6. Check:
   - `tail /opt/attendanceqr/backups/staging-deploy.log` shows `deployed`;
   - https://test.qrlog.az answers;
   - `docker network inspect qrlog-staging_edge` lists only Caddy and `qrlog-stg-*`.

## Then production

    sudo ops/deploy-prod.sh

— or the approved GitHub release, which runs the same script (see the release rule below). Never a
`docker compose … up` by hand: it skips the scan-peak window, the safety backup, the containers'
ceilings and the log archive, and recreates the backend with its log gone.

## What staging deliberately cannot do

Reach production through its configuration: not production's network, database, volumes or secrets, nor the
Docker socket (see «The boundary» above for what the build and a kernel escape still could). Photo upload,
face matching and push notifications are switched off — the app no-ops
each rather than failing. Staging must never send a notification to a real employee, write into the real photo
bucket, or spend money on a face API. If a change touches those paths, that part is verified in
production during a quiet hour, with the change already proven everywhere else.

## Release rule

Never deploy to production between **07:30–09:30** or **17:00–19:00**. Those are the scan peaks: a
mistake there means people cannot record that they came to work, and the record is what they are
paid on.

Production releases go through the manual GitHub Actions workflow — from Claude Code Cloud, a local Claude
Code session, `gh` or the GitHub website alike: preflight first, a person approves, the server checks
again and deploys exactly one commit of `main`. Setup, modes and what is refused where:
[CLOUD-DEPLOY.md](CLOUD-DEPLOY.md). `ops/deploy-prod.sh` stays the one script that does the work, by hand
or from that workflow.
