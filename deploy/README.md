# Deploying the cribbage server

One small Linux VPS runs the `cribserver` binary (game server, WebRTC),
which serves HTTPS itself with a Let's Encrypt certificate. The web page is
static files served by a [Cloudflare Worker](https://developers.cloudflare.com/workers/static-assets/)
(built by Workers Builds), so it loads even while the server is down, and
says so.

```
browser ──HTTPS──────────────────────► Cloudflare Worker cribbage.example.com
browser / Godot ──HTTPS, WSS (443)───► cribserver        api.cribbage.example.com
                ──WebRTC (UDP 7778)──► cribserver
```

Why this shape:
- **One instance only.** Games live in memory in one process, and SQLite
  is opened exclusively. Do not run replicas or put it behind an
  autoscaler.
- **UDP 7778 must reach the server directly.** App platforms that only
  route HTTP will not work.
- **Persistent disk** for the database in `/var/lib/cribbage`.

Any small machine with a public IPv4 address will do (Hetzner Cloud,
DigitalOcean, Linode, Vultr, AWS). The server uses about 50 MB idle, so
1 GB of memory is enough for family and friends; 2 vCPU / 2–4 GB is room
for many games at once. The expert bot's search is the main CPU cost, in
short bursts that burstable instances handle well. For AWS, see "AWS: a
Spot instance" below.

## Files

| File | Install as |
|---|---|
| `cribserver.conf` | `/etc/cribbage/cribserver.conf` (the server's settings) |
| `cribbage.service` | `/etc/systemd/system/cribbage.service` |
| `cribbage-s3-backup` | `/opt/cribbage/cribbage-s3-backup` (optional: copies backups to S3) |
| `cribbage-s3-backup.service`, `.timer` | `/etc/systemd/system/` (with the above) |
| `cribbage-dns` | `/opt/cribbage/cribbage-dns` (optional: keeps the DNS record on the address, with Cloudflare) |
| `cribbage-dns.service`, `.timer` | `/etc/systemd/system/` (with the above) |
| `cribbage-update` | `/opt/cribbage/cribbage-update` (optional: installs new releases by itself; see "Updating") |
| `cribbage-update.service`, `.timer` | `/etc/systemd/system/` (with the above) |
| `cribbage-update-test` | stays in the repository: tests `cribbage-update` against local builds (run it after changing either) |
| `expert-bundle.ref`, `release-expert-bundle` | stay in the repository: which expert bundle releases ship, and the script that publishes one |

## First install

On your machine, build a static Linux binary (pure Go, no cgo; it embeds
a copy of the web client too, for testing on a LAN):

```sh
cd server
CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -trimpath -o cribserver ./cmd/cribserver
scp cribserver root@SERVER:/tmp/
scp models-expert/expert-v1.bin root@SERVER:/tmp/expert.bin
```

On the server (Debian/Ubuntu shown):

```sh
# A user with no login shell, and its directories.
useradd --system --home /var/lib/cribbage --shell /usr/sbin/nologin cribbage
install -d -o cribbage -g cribbage -m 0700 /var/lib/cribbage
install -d -m 0755 /opt/cribbage
install -m 0755 /tmp/cribserver /opt/cribbage/
install -m 0644 /tmp/expert.bin /opt/cribbage/

# Settings, then the service. Edit cribserver.conf first (your domain and
# mail account) and create the secrets (see "Signing in and email" below
# for what they are): the service does not start without them.
install -d -m 0755 /etc/cribbage
install -m 0644 cribserver.conf /etc/cribbage/
install -m 0600 /dev/stdin /etc/cribbage/smtp-password <<< 'the-smtp-password'
# Once only: a new key locks the server out of the database (see below).
[ -e /etc/cribbage/email-key ] || openssl rand -hex 32 | install -m 0600 /dev/stdin /etc/cribbage/email-key
cp cribbage.service /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now cribbage
journalctl -u cribbage -f          # "email enabled", "web client" and "database backed up" lines

# Firewall: SSH, HTTPS, WebRTC.
ufw allow OpenSSH
ufw allow 443/tcp
ufw allow 7778/udp
ufw enable
```

Point `api.cribbage.example.com` (`tls-domain` in `cribserver.conf`) at
the server with an A record before starting it. On Cloudflare DNS, make it
**DNS only** (grey cloud), not proxied: the server gets its own
certificate on port 443, which a proxy would intercept, and every
per-address limit (sign-in attempts, connections, `/api/stop`) needs the
client's own address, which a proxy would replace with its own. The first request
to `https://api.cribbage.example.com/api/config` fetches the certificate,
taking a few seconds; it is kept in `/var/lib/cribbage/certs` and renewed
by itself. Then set up the web page: see "The web page on Cloudflare"
below.

On AWS, GCP or Azure the public IP is NATed rather than on the interface:
set `public-ip = <elastic/static IP>` in `cribserver.conf`, and open the same
ports in the cloud's security group.

Leave port 7777 closed: it listens on localhost only (the default). Port 7777 is for headless bots (`cmd/botclient`), which run on
the server itself; its protocol is not encrypted.

`rtc-public-only` makes the server ignore WebRTC addresses a client
offers on private, loopback or link-local networks, so nobody can make it
send packets into its own network. Leave it off to play on one machine or
a LAN.

## The web page on Cloudflare

The web client is static files in `server/web/static`, served by an
assets-only Worker. Workers Builds builds it straight from this repository
with `server/web/pages-build.sh` (named from when it was a Pages site),
which points the page at the server (`CRIBBAGE_SERVER`) and writes its
Content-Security-Policy and other headers to `_headers`, which Workers
serves as Pages did.

Create the `pages` branch first (`git push origin main:pages`). In the
Cloudflare dashboard, Workers & Pages → Create → Workers → Import a
repository, choose this repository, and set:

| Setting | Value |
|---|---|
| Worker name | anything, e.g. `claude-cribbage` |
| Branch | `pages` (see "Updating") |
| Build command | `sh pages-build.sh` |
| Deploy command | `npx wrangler deploy` |
| Root directory | `server/web` |
| Build variable | `CRIBBAGE_SERVER` = `https://api.cribbage.example.com` |

Turn off builds for other branches (previews), so pushes elsewhere do not
publish clients that may not match the server. Then add
`cribbage.example.com` under the Worker's Settings → Domains & Routes as a
custom domain. That is the address players use, and `public-url` in
`cribserver.conf`: emailed links open there, and passkeys belong to it.

There is deliberately no Wrangler configuration file in the repository:
`npx wrangler deploy` finds `dist` by itself and takes the Worker's name
from the build, so more than one Worker can build from the same branch
(see "A second site on the same instance"). Each build turns the Worker's
`workers.dev` address on, which only a configuration file could prevent;
that address shows your account's subdomain, and nothing links to it.

The server still serves its embedded copy of the page at
`https://api.cribbage.example.com`, but players should not use it:
passkeys do not work there, and it goes down with the server.

To check a build on your machine:

```sh
cd server/web && CRIBBAGE_SERVER=https://api.cribbage.example.com sh pages-build.sh
```

When the page cannot reach the server for about six seconds, it shows
"Can't reach the server" over whatever was on screen, and keeps trying;
it carries on when the server is back.

## Signing in and email

There are no passwords. Players sign in with an 8-digit code the server
emails them (the same email has a link that signs in the browser it is
opened in), with a passkey in the web client, or, in the desktop app, by
approving the code it shows from a device that is already signed in
("Sign in with browser"). There is no separate sign-up: someone who
enters an address with no account gets a code that creates one, and
chooses a username once it is entered. An account needs an email address; family
members can share one, and then the email has a code for each account.
Sessions last 90 days from the last time the device was used.

Codes work for 15 minutes. Five wrong codes end a sign-in, and ten wrong
codes for an account, from anywhere, stop its codes working for a while
(one more an hour); the link still works. Each account gets 10 emails,
then 1 every 5 minutes, and each address 20, then 1 every 5 minutes;
addresses that differ only by a `+tag` (and, at Gmail, by dots) count as
one, so they cannot be used to flood an inbox. A new-account code goes
to an address nobody has yet shown is theirs, so the server sends at
most 20 emails with only a new-account code, then 1 every 5 minutes,
however many places the requests come from, and each client address
gets 4 of them, then 1 an hour, so one address cannot use them all up.
Each request counts, resends and mistyped addresses included: past 4
in an hour, someone in the same house is told "sent" and gets nothing.
An address with accounts gets a new-account code in its sign-in email,
which costs nothing extra. Changing an account's address also mails an
address not yet shown, so each account gets 3 changes, then 1 every 8
hours, and all accounts together 20, then 1 every 15 minutes. The reply to "email me a code" is the same whether or not the
account exists, so the page cannot be used to find out who plays.

**Stopping email.** Every email ends with a link (and a one-click
`List-Unsubscribe` header, which mail apps show as "Unsubscribe") that
stops all email to its address and its `+tag` variants: for someone who
got codes they did not ask for. It deletes nothing and signs nobody out;
an account whose address is stopped can still sign in with a passkey or a
signed-in device. The server keeps a keyed hash of the address, not the
address. Only you can undo it, once you know the address is theirs:

```sh
sudo cribserver admin -socket /run/cribbage/admin.sock allow-email <address>
```

**Bounces and complaints.** With Amazon SES, turn on the account-level
suppression list, so SES itself stops sending to addresses that bounce or
mark an email as spam (from CloudShell, in the SES region):

```sh
aws sesv2 put-account-suppression-attributes --suppressed-reasons BOUNCE COMPLAINT
aws sesv2 get-account --query SuppressionAttributes   # check
```

**The log** says `sign-in code asked for` with how many accounts the name
matched (never the name), `email sent` with the kind of email, and why an
email was not sent (`email not sent: ...`); a failed send logs the mail
server's error. `journalctl -u cribbage | grep -E "sign-in|email"`
shows them.

So email must work before anyone can play. You need an SMTP account that
may send from your domain, for example Postmark, Resend, Amazon SES, or
your mailbox provider's SMTP login. Set up SPF and DKIM for the sender
domain as the provider describes, or the codes land in spam. The install
steps above create the two secrets, `/etc/cribbage/smtp-password` and
`/etc/cribbage/email-key`.

Email addresses are stored encrypted with that key (AES-256-GCM), so the
database and its backups reveal none without it. **Back the key up
somewhere safe, apart from the database backups.** Without it the server
will not start on this database or any of its backups: it refuses any key
but the one the database was first used with ("the email key does not
match"), and systemd restarts it every 2 seconds. A key that came from
`CRIBBAGE_EMAIL_KEY` or the default `<db>.email-key` is not in the backup
folder either, so keep it with the one above.

Put your values in `/etc/cribbage/cribserver.conf` (`public-url`, `smtp`,
`smtp-user`, `mail-from`), then run
`systemctl daemon-reload && systemctl restart cribbage`. The log says
`email enabled`. Port 465 uses TLS from the start; other ports must offer
STARTTLS, and the server refuses to send without it. `public-url` must be
the HTTPS address players use: the links point there, and passkeys are
tied to its host name, so changing the domain later makes existing
passkeys stop working (players sign in by email and add new ones).

Without `smtp`, the server writes every email, codes included, to its log
instead. That is only for testing on your own machine: nobody else can
sign in.

**Changing an address** takes two links: one sent to the current address
(so someone using a device left signed in cannot take the account), then
one to the new address. **Account → Sign out other devices** ends every
other session.

**When someone cannot sign in** (they lost access to their email, or
someone else changed it), check that it is really them, then on the
server:

```sh
sudo cribserver admin -socket /run/cribbage/admin.sock set-email <username> <address>
```

Codes then go to the new address, every device is signed out, and the
account's passkeys are removed, since whoever took the account may have
added one; the old address is told. The command talks to the running
server through `/run/cribbage/admin.sock`, which only root and the
`cribbage` user can open (`/opt/cribbage/cribserver` if it is not on your
PATH).

**Bots.** Headless clients (`cmd/botclient`) cannot read email. They sign
in to bot accounts, which have no address, with a shared secret: create
`/etc/cribbage/bot-key` (`openssl rand -hex 16`), uncomment `bot-key-file`
in `cribserver.conf` and its `LoadCredential=` line in `cribbage.service`,
and run `botclient -key-file`. Without a bot key, bots cannot sign in.
The bot key cannot sign in to a person's account.

## Deleting accounts

Players delete their own accounts under **Account**. A link is mailed to
their address (it works for an hour) and the account goes only when they
open it and confirm. (A bot account, which has no address, is deleted
when its username is typed again.) Deleting ends their unfinished games (resigning those
in progress), removes the account, its address and invites, and frees the
username. Their finished games stay in their opponents' history as
"Deleted player". To delete an account yourself:

```sh
sudo cribserver admin -socket /run/cribbage/admin.sock delete-account <username>
```

It asks you to type the username again. `-yes` skips that, and goes before
the command: `admin -socket … -yes delete-account <username>`. A deleted
account stays in database backups until they rotate out (a week by
default), with its address encrypted.

## Privacy and bug reports

The web client links to a privacy page (`/privacy.html`, also linked from
the Godot client) saying what the server keeps. It is written for this
server as configured here, the page on Cloudflare included; if you
change what is kept (access logs, a third-party STUN or TURN server,
longer backups), update
`server/web/static/privacy.html`. Both clients have a "Report a bug" link,
which goes to `report-url` in `cribserver.conf`.

## Updating

Clients carry a protocol version, and the server refuses clients built for
another one with a message to update. The web client reloads itself once
when that happens, so update the server first and the page right after;
Godot builds must be replaced. Bump
`PROTOCOL_VERSION_CURRENT` in `proto/cribbage/v1/cribbage.proto` (and
`PROTOCOL_VERSION` in `app.js`) when a change would break older clients.

Games survive restarts: every move is committed before anyone sees it, and
clients reconnect and resume by themselves within a few seconds.

### Releases (the usual way)

GitHub builds the server; the server installs it:

```sh
git tag server-v0.8.0 && git push origin server-v0.8.0
# within ~5 minutes the server runs it:
curl https://api.cribbage.example.com/api/version     # server-v0.8.0
git push origin main:pages      # then the web page (Workers Builds builds it in a minute or so)
```

The tag runs `.github/workflows/server-release.yml`: the server's tests,
then Linux builds for arm64 and amd64 stamped with the tag, published with
the expert bundle and a `SHA256SUMS` as a GitHub release (not marked
"latest": the desktop clients send players to the latest release). The
web page is built only from what is pushed to `pages`, so commits on `main` reach players
when you deploy, not before; wait for `/api/version` before pushing `pages`
when the protocol version changed.

On the server, `cribbage-update` (every 5 minutes, by its timer) installs
the newest `server-v*` release. It checks the files against `SHA256SUMS`
and the binary's `-version`, stops the server, copies the database to
`/var/lib/cribbage/pre-update/`, keeps the old binary and bundle as
`cribserver.prev` and `expert.bin.prev`, and starts the new one. If
`/api/version` does not give the new tag within 90 seconds it puts the old
binary, bundle and database back and restarts that, and does not try that
tag again (a newer one is tried). `journalctl -u cribbage-update` says what
it did; `/var/lib/cribbage-update/` holds the installed and failed tags.

To turn it on (once, as root, from a checkout of `deploy/`):

```sh
apt install curl python3    # usually there already; it checks the server with curl
install -m 0755 cribbage-update /opt/cribbage/
cp cribbage-update.service cribbage-update.timer /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now cribbage-update.timer
systemctl start cribbage-update && journalctl -u cribbage-update   # once now, to check it
```

Its first run installs the newest release even when the same code is
already running, since it does not yet know what is installed.

To go back by hand: `systemctl stop cribbage`, move the `.prev` files over
the current ones, copy `pre-update/*` back over the database if the new
release changed it, and start the server. Then push a newer tag, or the
updater installs the release you left again on its next run unless it is
recorded in `/var/lib/cribbage-update/failed-tag` (write the tag there).

**The expert bundle** is not in git. Releases ship the one named in
`deploy/expert-bundle.ref`, whose hash the workflow checks. When a new
bundle is trained, publish it and commit the reference before tagging:

```sh
deploy/release-expert-bundle          # server/models-expert/expert-v1.bin by default
git commit deploy/expert-bundle.ref -m "expert bundle: ..."
```

The server refuses to start with a bundle that lacks what a level needs
(from PLAN M43 on, the very hard level needs the pegging policy in
`expert-v1.bin`), and the updater then puts the old release back.

### By hand

Without the updater, build as in "First install" and:

```sh
scp cribserver root@SERVER:/tmp/
ssh root@SERVER 'install -m 0755 /tmp/cribserver /opt/cribbage/ && systemctl restart cribbage'
```

When the bundle changes, copy it with the binary
(`scp models-expert/expert-v1.bin root@SERVER:/tmp/expert.bin`, then
`install -m 0644 /tmp/expert.bin /opt/cribbage/` before the restart).

Pages left open notice a new page (each build writes its commit to
`version.json`; open pages check it every 10 minutes, when shown again,
and after reconnecting) and offer "Reload", reloading by themselves only
in a tab nobody is looking at and with no sign-in under way. Games are on
the server, so reloading loses nothing. A page the server refuses as too
old says it is updating, then reloads.

## Backups

The server writes a compacted copy of the database to
`/var/lib/cribbage/backups/cribbage-<UTC time>.db` every 24 hours, keeping
the newest 7 (`-backup-dir`, `-backup-every`, `-backup-keep`). At startup
it writes one only if the newest is a day old, so restarts (or a crash
loop) do not pile them up. Writes pause while a backup runs; for a database of tens
of MB that is well under a second.

Backups on the same disk do not survive losing the machine. Copy them off
it, for example with a nightly cron job on another machine:

```sh
rsync -a root@SERVER:/var/lib/cribbage/backups/ ~/cribbage-backups/
```

with your provider's volume snapshots, or on AWS with the S3 job in "AWS:
a Spot instance" below. Keep them private, although
there is little in them to use: there are no passwords, addresses are
encrypted, and session tokens are stored hashed, so a backup cannot be
used to sign in as anyone.

You cannot copy the live `cribbage.db` with `sqlite3 .backup` or
Litestream while the server runs: it holds an exclusive lock.

To restore:

```sh
systemctl stop cribbage
cd /var/lib/cribbage
mv cribbage.db cribbage.db.broken
mv cribbage.db-wal cribbage.db.broken-wal 2>/dev/null; rm -f cribbage.db-shm   # the WAL may hold the latest moves
cp backups/cribbage-YYYYMMDD-HHMMSS.db cribbage.db
chown cribbage:cribbage cribbage.db
systemctl start cribbage
journalctl -u cribbage -n 20   # "the email key does not match": wrong key, see above
```

To look at the latest moves in the broken copy, copy `cribbage.db.broken`
and `cribbage.db.broken-wal` elsewhere as `x.db` and `x.db-wal`, and open
`x.db` with `sqlite3`.

## AWS: a Spot instance

A `t4g.micro` (2 vCPU, 1 GB, ARM) costs a fraction of its on-demand price
as a Spot instance. AWS can take Spot capacity back with two minutes'
warning. Set up as below, it then shuts down cleanly and starts again when
capacity returns, so the cost is a gap in service, usually minutes and
rarely hours, not lost data.

The server is built for that. It saves every move before anyone sees it,
and on shutdown it finishes what it is doing and closes the database;
`Restart=always` brings it back after a crash. A `kill -9` in the middle of
20 live games lost none: all came back, and clients reconnected by
themselves. An interruption loses only what is held in memory: sign-in
codes and device approvals not yet used (players ask for another) and
connections (clients reconnect, or players reload the page). Accounts,
sessions, passkeys, invites and games are on disk.

What decides whether data survives is the disk, so all of the settings
below matter.

### 1. Build for ARM

Graviton (`t4g`) instances are ARM, so build with `GOARCH=arm64` instead
of `amd64` in "First install".

### 2. Bucket and role (for the S3 backup job)

The server's backups are on its own disk; copy them to S3 so that losing
the disk loses nothing. Run this once from your machine with the AWS CLI
(replace the bucket name, which must be unique across all of S3, and the
region):

```sh
B=cribbage-backups-SOMETHING-UNIQUE R=us-east-1
aws s3api create-bucket --bucket $B --region $R \
  --create-bucket-configuration LocationConstraint=$R   # omit this line for us-east-1
aws s3api put-bucket-versioning --bucket $B --versioning-configuration Status=Enabled
aws s3api put-bucket-lifecycle-configuration --bucket $B --lifecycle-configuration '{"Rules":[{
  "ID":"expire","Status":"Enabled","Filter":{"Prefix":"backups/"},
  "Expiration":{"Days":7},"NoncurrentVersionExpiration":{"NoncurrentDays":1},
  "AbortIncompleteMultipartUpload":{"DaysAfterInitiation":1}}]}'

# A role the instance runs as, which may only add files under backups/.
aws iam create-role --role-name cribbage-server --assume-role-policy-document \
  '{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"Service":"ec2.amazonaws.com"},"Action":"sts:AssumeRole"}]}'
aws iam put-role-policy --role-name cribbage-server --policy-name s3-backup --policy-document \
  "{\"Version\":\"2012-10-17\",\"Statement\":[{\"Effect\":\"Allow\",\"Action\":[\"s3:PutObject\",\"s3:AbortMultipartUpload\"],\"Resource\":\"arn:aws:s3:::$B/backups/*\"}]}"
aws iam create-instance-profile --instance-profile-name cribbage-server
aws iam add-role-to-instance-profile --instance-profile-name cribbage-server --role-name cribbage-server
```

The server can add backups but cannot list, read or delete them. If it is
broken into, it can still overwrite them, and versioning keeps the
original for only a day (`NoncurrentDays`), so check S3 within a day of a
break-in; a longer `NoncurrentDays` keeps them longer, but deleted accounts
then stay in S3 that much longer too (change the privacy page). New buckets block public access and
encrypt at rest by default.

S3 keeps each backup for 7 days, plus a day as an old version, each
rounded up to midnight UTC and deleted some hours after that: up to about
10 days, as the privacy page says about deleted accounts. If you keep them longer, change the sentence about
backups in `server/web/static/privacy.html` too. A week of backups of a
small database costs well under a cent a month.

### 3. Launch the instance

In the EC2 console, under **Advanced details**:

- **Purchasing option:** Spot instances, then Customize. Set **Request
  type** to *Persistent* and **Interruption behavior** to *Stop*.
  *Terminate* (the default) deletes the instance and its disk, database
  included. *Stop* keeps the disk, and with a persistent request AWS starts
  the instance again when capacity returns.
- **IAM instance profile:** `cribbage-server`.
- **Metadata version:** V2 only.

Under **Storage**, set the root volume to 8 GB gp3 and **Delete on
termination** to *No*. The disk then survives even if the instance is
terminated by mistake.

Use a Debian 13 or Ubuntu 24.04 arm64 image. The security group should
allow TCP 22 (from your IP only), TCP 443, and UDP 7778.

The same with the CLI (find the image ID and root device name for your
region in the console; Debian's is `/dev/xvda`, Ubuntu's `/dev/sda1`):

```sh
aws ec2 run-instances --instance-type t4g.micro --image-id ami-... \
  --key-name YOUR-KEY --security-group-ids sg-... \
  --iam-instance-profile Name=cribbage-server \
  --metadata-options HttpTokens=required \
  --instance-market-options 'MarketType=spot,SpotOptions={SpotInstanceType=persistent,InstanceInterruptionBehavior=stop}' \
  --block-device-mappings 'DeviceName=/dev/xvda,Ebs={VolumeSize=8,VolumeType=gp3,DeleteOnTermination=false}'
```

### 4. The address

The instance's public IP changes every time it stops and starts, which
a Spot interruption does, and both DNS and WebRTC (`public-ip`) depend on
it. `cribbage-dns` keeps up: at boot (before the game server starts) and
hourly, it checks that the A record for `api.cribbage.example.com` points
at the instance's public address (from the EC2 metadata service) and is
DNS only, and that `public-ip` in `cribserver.conf` matches; it fixes
whichever is wrong, restarting the game server if `public-ip` changed.
After an interruption, players reach the server again once the record's
60-second TTL runs out.

An **Elastic IP** keeps the address through stops instead, so DNS never
changes and `cribbage-dns` only ever confirms. It costs nothing more while
the instance runs (every public IPv4 address on AWS is billed hourly,
about $3.60 a month), but it is billed while the instance is stopped too.
Either way, install `cribbage-dns`; with an Elastic IP, associate it with
the instance and point the record at it first.

It needs a Cloudflare API token that can edit DNS in that zone and
nothing else: in the Cloudflare dashboard, My Profile → API Tokens →
Create Token → the "Edit zone DNS" template, with Zone Resources set to
Include → Specific zone → your domain. Copy the token, and the zone's ID
(the domain's Overview page, "Zone ID", lower right). On the server:

```sh
install -m 0600 /dev/stdin /etc/cribbage/cloudflare-token <<< 'the-token'
install -m 0755 cribbage-dns /opt/cribbage/
cp cribbage-dns.service cribbage-dns.timer /etc/systemd/system/
# Edit CLOUDFLARE_ZONE_ID and CRIBBAGE_DNS_NAME in the .service file, then:
systemctl daemon-reload
systemctl enable cribbage-dns.service cribbage-dns.timer
systemctl start cribbage-dns.timer
systemctl start cribbage-dns      # once now, to check it
journalctl -u cribbage-dns        # "api... already points at 203.0.113.10"
```

If it cannot reach Cloudflare at boot, the game server starts anyway, and
the next hourly run tries again.

### 5. Install

Follow "First install" and "Signing in and email". AWS images do not
allow root to log in: SSH as `admin` (Debian) or `ubuntu` (Ubuntu), copy
files to its home instead of `root@SERVER:/tmp/`, and run the commands
with `sudo`. Amazon SES works as the mail account. Then:

**Fit the server to 1 GB.** `cribbage.service` is sized for 2 GB. Override
it with `systemctl edit cribbage` and these lines:

```ini
[Service]
Environment=GOMEMLIMIT=550MiB
MemoryHigh=600M
MemoryMax=700M
```

Then add swap as a cushion; cloud images come without it:

```sh
fallocate -l 1G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
echo '/swapfile none swap sw 0 0' >> /etc/fstab
```

**Turn on the S3 job:**

```sh
apt install awscli    # Debian 13; on Ubuntu, AWS's installer:
                      # https://docs.aws.amazon.com/cli/latest/userguide/getting-started-install.html
install -m 0755 cribbage-s3-backup /opt/cribbage/
cp cribbage-s3-backup.service cribbage-s3-backup.timer /etc/systemd/system/
# Edit CRIBBAGE_S3_URL and AWS_REGION in the .service file, then:
systemctl daemon-reload
systemctl enable --now cribbage-s3-backup.timer
systemctl start cribbage-s3-backup      # once now, to check it
journalctl -u cribbage-s3-backup        # "uploaded cribbage-....db to s3://..."
```

The job checks hourly and uploads each new backup once. It remembers what
it uploaded in `/var/lib/cribbage-s3-backup`. It fails when an upload
fails, and when the newest backup is over 26 hours old (the server's own
backup failing logs only `database backup failed`); `systemctl --failed`
shows it. **Nothing tells you otherwise.** For an alert, make a check at a
dead-man's-switch service (healthchecks.io has a free tier) with a 25-hour
period and set `Environment=CRIBBAGE_PING_URL=https://hc-ping.com/...` in
the .service file: the job pings it after each good run, so a failed
backup, upload, timer or machine all stop the pings. Credentials come from the
instance's role, so there are no keys on the machine.

**Keep the email key out of S3.** Store `/etc/cribbage/email-key` in a
password manager. A backup without its key cannot be read, so the two
should not be lost together, or stolen together.

### Restoring onto a new instance

Launch and install as above, with the same email key, **but do not turn on
the S3 job yet**: the new server's first backup is of its empty database,
and once uploaded it is the newest file in S3. Copy a backup down from your
machine (the instance's role cannot read the bucket; `B` is your bucket
name):

```sh
aws s3 ls s3://$B/backups/
aws s3 cp s3://$B/backups/cribbage-YYYYMMDD-HHMMSS.db .
scp cribbage-YYYYMMDD-HHMMSS.db admin@SERVER:   # then sudo mv it into /var/lib/cribbage/backups/
```

and follow "To restore" under Backups. Then delete the empty first backup
from `/var/lib/cribbage/backups/` and turn on the S3 job. `cribbage-dns`
points DNS at the new instance at boot (with an Elastic IP, move it to the
new instance instead).

### Housekeeping

- **To shut it down for good**, cancel the Spot request first (EC2 →
  Spot Requests → Cancel), then terminate the instance. Otherwise the
  persistent request launches a fresh, empty instance to replace it.
  Then delete the kept volume, and release any Elastic IP, which costs
  money while it is not in use.
- **You can stop and start it yourself** like any instance, for example to
  change its type.
- **Set a budget alert** (Billing → Budgets, for example $10 a month) to
  catch anything left running.

### A second site on the same instance

A second, separate site (`play.example.org`, say) can share the machine
with its own server: its own accounts, database, emails and passkeys, and
nothing in it names the first site. Port 443 belongs to the first server,
so the second serves HTTPS on another port and gets its certificate
through Let's Encrypt's HTTP challenge on port 80 (`acme-http`; the
challenge on 443 is tried first, fails against the first server, and is
logged once per certificate). Players see the port only in the server
address (`https://api.play.example.org:8443`). Networks that allow only
web traffic block the port, but they block WebRTC's UDP port too. Both
names point at the same address, so anyone who looks up both can see they
share a machine.

**Memory.** Both servers share it: on a 1 GB machine give each
`GOMEMLIMIT=320MiB`, `MemoryHigh=360M` and `MemoryMax=400M` (a
`systemctl edit` override, as in "Fit the server to 1 GB"). Idle, each
uses about 35 MB; a game against the expert bot holds about 0.6 MB while
it is in memory, so each fits a few hundred at once.

**Cloudflare.** Point `api.play.example.org` at the instance (DNS only),
and let the existing Cloudflare token edit the new zone too (My Profile →
API Tokens → edit it → add the zone), or make a second token. For email,
verify the new domain in SES (a subdomain such as `play.example.org`
keeps it apart from any mail the domain already has) with its DKIM
records. Then a second Worker as in "The web page on Cloudflare", with
`CRIBBAGE_SERVER=https://api.play.example.org:8443` and the new custom
domain; it builds from the same `pages` branch.

Open TCP 8443, TCP 80 and UDP 7779 in the security group.

**On the server**, everything gets a copy under its own name
(`cribbage-play` here), run by the same `cribbage` user. The release
updater replaces only the server binary and the bundle, so first copy
the current `cribbage-dns` from this repository to `/opt/cribbage/` (older
copies cannot restart a server other than `cribbage`):

```sh
install -d -o cribbage -g cribbage -m 0700 /var/lib/cribbage-play
install -d -m 0755 /opt/cribbage-play /etc/cribbage-play
install -m 0755 /opt/cribbage/cribserver /opt/cribbage/cribbage-update /opt/cribbage/cribbage-dns /opt/cribbage-play/
install -m 0644 /opt/cribbage/expert.bin /opt/cribbage-play/
openssl rand -hex 32 | install -m 0600 /dev/stdin /etc/cribbage-play/email-key   # keep it in a password manager too
install -m 0600 /etc/cribbage/smtp-password /etc/cribbage-play/
```

`/etc/cribbage-play/cribserver.conf`: copy the first one and change

```ini
http = :8443
acme-http = :80
tls-domain = api.play.example.org
tls-cache = /var/lib/cribbage-play/certs
tcp = 127.0.0.1:7779
rtc-port = 7779
db = /var/lib/cribbage-play/cribbage.db
backup-dir = /var/lib/cribbage-play/backups
expert = /opt/cribbage-play/expert.bin
admin-socket = /run/cribbage-play/admin.sock
public-url = https://play.example.org
mail-from = cribbage@play.example.org
```

Units: copy each installed one from `/etc/systemd/system` and change its
`/etc/cribbage`, `/var/lib/cribbage` and `/opt/cribbage` paths to the
`-play` ones. This does it, and leaves names such as
`/var/lib/cribbage-s3-backup` alone:

```sh
P='s#(/etc|/var/lib|/opt)/cribbage(/|$| )#\1/cribbage-play\2#g'
sed -E "$P; s/^RuntimeDirectory=cribbage$/RuntimeDirectory=cribbage-play/" cribbage.service > cribbage-play.service
```

then, by hand:

- `cribbage-play.service`: the memory override above.
- `cribbage-play-update.service` and `.timer` (the timer copied as is):
  add `Environment=CRIBBAGE_DIR=/opt/cribbage-play` and
  `Environment=CRIBBAGE_SERVICE=cribbage-play`, set
  `StateDirectory=cribbage-play-update`, and order it after
  `cribbage-play-dns.service`.
- `cribbage-play-dns.service` and `.timer`: the new zone's ID,
  `CRIBBAGE_DNS_NAME=api.play.example.org`,
  `Environment=CRIBBAGE_SERVICE=cribbage-play` and
  `Before=cribbage-play.service`. With a shared token, keep
  `LoadCredential=cloudflare-token:/etc/cribbage/cloudflare-token`: systemd
  reads it before the service starts, so the sandbox needs no access to
  `/etc/cribbage`.
- `cribbage-play-s3-backup.service` and `.timer`: keep
  `ExecStart=/opt/cribbage/cribbage-s3-backup`, and set
  `CRIBBAGE_S3_URL=s3://YOUR-BUCKET/backups/play/` (inside `backups/`, so
  the instance's role may write it and the bucket's expiry rule applies),
  `CRIBBAGE_BACKUP_DIR=/var/lib/cribbage-play/backups`,
  `ReadOnlyPaths=/var/lib/cribbage-play`, and
  `cribbage-play-s3-backup` for `StateDirectory` and `HOME`.

Then:

```sh
systemctl daemon-reload
systemctl enable cribbage-play-dns cribbage-play
systemctl start cribbage-play-dns cribbage-play
curl https://api.play.example.org:8443/api/version     # fetches the certificate
systemctl enable --now cribbage-play-dns.timer cribbage-play-update.timer cribbage-play-s3-backup.timer
```

Its updater's first run reinstalls the current release, having no record
of one. For the admin commands,
`cribserver admin -socket /run/cribbage-play/admin.sock ...`. When
restoring a backup of the first site, ignore the `play/` folder in S3.

## Limits

All built in; the numbers are in `internal/server` (`DefaultAuthLimits`,
`DefaultGameLimits`).

**Signing in.** Remote clients get 20 sign-in attempts (codes, links,
passkeys), then 10 a minute; 5 emailed codes per address, then 1 every 5
minutes, so one address cannot try many accounts. Wrong codes and emails are also limited per account and
per email address, and new-account emails per address and from everyone together (see
"Signing in and email"). Stop links are limited to 10, then 10 a minute. IPv6 addresses count by their /64. The address is the one
WebRTC packets come from, so it is the player's real address even if
signaling passes through a proxy. Connections from localhost (bots on the
server) are not limited.

**Connections.** At most 20 per address and 750 in all (an idle one
holds up to about 600 KB, so 750 fit the 1 GB machine); one that has
not signed in within 30 seconds is closed, or within 20 minutes once it
has asked for a code (time to read the email). Messages over 64 KB are
refused. WebRTC connection setups: 10 at once per address and 200 in all,
each with at most 32 network addresses. HTTP requests time out after 30
seconds.

**Requests and CPU.** Once signed in, a player may make 60 requests at
once, then 10 a second, across all their connections. Bot moves are
computed on all but one CPU at most, so bot games played as fast as a
script can go cannot slow everyone else.

**Sessions.** Logging out ends the session on the server, and expired
sessions are deleted hourly.

**Games and invites, per player.**
- 20 unfinished games, of which 5 against the computer, and 1 open game.
  Waiting "Find a match" requests count as games.
- 5 invites sent and awaiting an answer; 20 waiting for one player's
  answer; one at a time between two players. Invites and open games
  nobody takes up are withdrawn after 48 hours.
- A game between people with no move for 60 days, or against the computer
  for 30, ends unfinished.

**Memory.** A game nobody has touched for 10 minutes goes to sleep: it
leaves memory and is rebuilt from the database the moment anyone opens it
or moves. Slow games, such as a move every few days, cost only their
database rows, so memory follows how many people are playing right now.

**Web page.** The page has a Content-Security-Policy allowing only its
own script and stylesheet and its server, so injected markup could not
run script. Cloudflare sends it from `_headers`; the server sends
the same for its embedded copy.

## TURN (optional)

A server with a public IP is reachable from nearly every home network, so
start without TURN. If players on networks that block UDP (some offices
and schools) cannot connect, run [coturn](https://github.com/coturn/coturn)
on this machine on port 3478 (and 5349 for TLS; 443 belongs to cribserver), open
those ports, and set `ice-servers = turn:api.cribbage.example.com:3478` in
`cribserver.conf` (with
credentials as coturn is configured); browsers get the list from
`/api/config`.

## Desktop clients

GitHub Actions builds the Linux and Windows clients and publishes them
on the repository's Releases page (`.github/workflows/desktop-clients.yml`).
Once, set the repository variable `CRIBBAGE_SERVER` (Settings → Secrets
and variables → Actions → Variables) to the server's address as the web
page uses it, `https://api.cribbage.example.com`; release builds then
connect to `wss://api.cribbage.example.com/rtc` without players typing it.

To release, tag the commit and push the tag:

```sh
git tag client-v1.0.0 && git push origin client-v1.0.0
```

The workflow downloads Godot and its export templates (checked against
their published hashes, and cached between runs), builds both clients and
creates the release `client-v1.0.0` with
`Cribbage-1.0.0-linux-x86_64.zip` and `Cribbage-1.0.0-windows-x86_64.zip`.
To try a build without releasing, run the workflow by hand (Actions →
Desktop clients → Run workflow); its zips are kept with the run for a
week. When a protocol change makes the server refuse old clients, deploy
the server, then release: the client tells players to choose "Updates",
which opens the latest release.

The Windows build is not signed, so Windows warns before the first run
("More info", then "Run anyway"); the README in each zip says so. There
is no macOS build.

`client-godot/export.sh` builds the same zips on your machine, with the
editor and templates that `client-godot/ci/install-godot.sh` installs.
