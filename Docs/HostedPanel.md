# Hosted public access with Nebula

Player linking uses the same Discord `/authorize` command on hosted, self-hosted
and private panels. The bot sends a private link to `auth.se-servers.net` and
checks guild membership and roles. Configure player policies on **Access**.
See [Player authentication](PlayerAuthentication.md).

Nebula provides a public URL for the complete existing Quasar application:
`https://dash.se-servers.net/my-server-panel/`. Servers, worlds, supervision
and credentials stay on the Quasar machine. One shared public hostname serves all
panels; customers do not configure subdomains, router forwarding or certificates.

This implementation is under integration. **Stripe billing is
implemented with checkout disabled by default pending operator onboarding.**
Configured Nebula platform super admins can enroll free; ordinary accounts remain
pending until checkout is enabled and payment is independently verified.
Live deployment and provider verification remain required before customer launch.
The operator accepts shared-origin plugin risk and uses retrospective enforcement
without customer preapproval.

Post-install access setup starts at `/setup` on the configured Quasar address.
Guided installers open it after installation and health checks; manual installs
can open it after starting Quasar. It uses the same administrator/access dialog
as **Security → Manage access setup**. A saved self-deploy choice completes setup
and opens Security. Hosted setup completes only after activation and fresh
matching tunnel/application health. The existing private enrollment file retains
completion across restarts and repeat installs. Pending, cancelled or failed
attempts remain resumable and may prompt again; completion stops automatic prompts.
Cancellation preserves private identity and does not cancel a paid subscription.
Existing saved choices remain compatible. Explicit reopening is always available.

## Subscription

The confirmed price is **€2.99 per month in EUR, including applicable customer
taxes**, with processing fees absorbed. Exactly one customer corresponds to one
panel/tunnel and one subscription; combined panel billing is not offered.
The existing yearly plan is €29.99/year in EUR, including applicable taxes.
Choose the billing period on Nebula and review the recurring total before payment.
The hosted setup dialog explains before checkout:

> Your subscription provides hosted access to your Quasar panel and also supports ongoing development and future CometWorks projects.

This is a paid service subscription. It does not grant entitlement to unreleased
projects or promise specific future deliverables.

Qualifying private EU consumer purchases can use ordinary Stripe under Dutch KOR
while the operator's dated, whole-business eligibility approval is current. Other
supported purchases use Stripe Managed Payments (Sold through Link) as merchant of
record. Nebula shows the seller/tax treatment before checkout and binds it to the
billing account. KOR does not exempt Link's sales. Renewals beyond KOR approval
pause at Stripe; valid paid access remains. Explicit owner cancellations remain
canceled after an operator approval update. Customer-type or region changes never
automatically change the seller; contact support to review an incompatible change.
Cards, Apple Pay, Google Pay and Link are supported where available. Paid checkout
stays disabled pending runtime credentials, real payment/country controls and
existing release acceptance. See [Nebula billing setup](https://github.com/CometWorks/nebula/blob/main/docs/billing.md).

## Setup

1. Open Quasar through an existing administrator session (normally trusted local
   access for a fresh installation). If no subject or claim mapping grants the
   admin role, setup first asks for an **Administrator SteamID64 or profile URL**.
   Enter a 17-digit ID or a Steam Community profile URL. Quasar resolves vanity
   URLs automatically before saving; a failed lookup saves nothing.
   **Save administrator and continue** persists the admin mapping to `rbac.json`.
   Existing admin mappings skip this step. A remote Steam sign-in alone cannot
   claim an unconfigured panel. A platform super-admin entitlement supplies free
   hosting; it does not grant a role in local Quasar. Steam must be enabled before
   public enrollment.
2. The first interactive administrator session shows **Set up administrator
   access**. Like the server import wizard, it shows a step progress indicator and
   two large choices: **Self-deploy** and **Use hosted panel**. Select one, then
   choose **Next**. **Cancel** closes setup; **Back** returns from hosted settings
   without discarding the name you entered. Existing
   network/security settings are preserved. Headless startup does not wait for a
   browser decision. Reopen the dialog using **Security → Manage access setup**.
3. For hosted access, enter a name of 3–63 lowercase letters/digits separated by
   single dashes. No underscores, leading/trailing/doubled dashes or reserved
   portal route names. The dialog previews the public address.
4. Choose **Start hosted enrollment**, then sign into Steam on Nebula and confirm
   the installation you just configured. The larger setup dialog switches to a
   connection screen with live status and a four-stage progress bar
   for enrollment, activation, tunnel connection and dashboard verification.
   **Continue enrollment with Steam** remains available if the new tab is blocked.
   While connecting, **Cancel** is the only footer action: it stops the local
   hosted setup/connection without canceling an existing subscription or deleting
   the private identity. A name collision is reported before
   activation; return to Quasar and choose another name. The browser link expires
   after 15 minutes; Quasar notices an unclaimed expiry and permits a new attempt.
5. Quasar automatically retrieves the bound installation credential after
   activation. Run Quasar through its packaged **Bootstrap** launcher/service to
   maintain the hosted connection. Direct worker development runs do not start a
   connector. Readiness requires fresh confirmation of both frpc registration and
   local worker readiness. Enrollment alone does not confirm connectivity.
   **Open Quasar dashboard** appears as a primary button only after active hosting
   and fresh health for this panel confirm both are ready. It opens the dashboard
   in the current browser tab. **Done** closes setup;
   **Manage Nebula hosting and billing** opens your Nebula account. **Self-deploy**
   is available only on the access-method selection screen, never on later hosted
   steps or when reopening a completed enrollment.
6. Once the panel is ready, the last step asks for a **direct connection UDP port**
   (default 3479). Allow inbound UDP on it in the host firewall, the cloud
   provider's firewall or security group, or a home router port forward. **Save and
   test** asks Nebula to send one datagram to that port from the internet and
   reports whether it arrived. **Skip for now** keeps every browser on the tunnel.
   Existing hosted panels see this step once after upgrading. Reopen it with
   **Configure direct connection port** on the ready screen. See
   [direct connection port](QuasarWebRtc.md#fixed-direct-connection-port).

There are no customer frp commands or pasted credentials. Canceling an incomplete
connection stops the connector without deleting the private identity; selecting
the same hosted name reconnects it. An enrolled public name cannot currently be
renamed through the wizard.

## Security and routing

Nebula checks hosting entitlement and selects the tunnel from the first URL
segment. Quasar retains Steam/RBAC, API/service credentials and machine endpoint
policies. A private proof added by the local connector is accepted only from a
loopback socket and for the enrolled prefix. Hosted requests never receive
trusted-loopback or same-subnet administrator bypass. Requests with Origin remain
forbidden on machine-only endpoints. Machine credentials are still required.

The prefix is applied as ASP.NET PathBase before endpoint routing and Steam
callbacks. Core navigation, styles/scripts, downloads, update reloads, cookies,
antiforgery and service-worker scopes use that base. Root-relative plugin menu
and stylesheet links are resolved through Quasar's application base. Plugins
must likewise resolve their own iframe/module/browser API URLs against the
application base or their module URL. The matching Entity Viewer changes do this.
The gateway forwards complete HTTP/WebSocket traffic without a feature allowlist.

The hosted browser origin never replaces existing Agent/Host discovery or local
control addresses. When an administrator explicitly supplies the exact hosted
HTTPS panel URL as a control address, Host enrollment/update downloads and
Host/Agent WebSockets preserve its prefix. Other arbitrary path-based control
addresses remain invalid. Bootstrap owns frpc outside web-worker updates; its upstream WSS
connection reconnects unattended. Manager outages, expiry or suspension close
hosted access without changing game-server goal state or local access.

### Access revocation and reactivation

When Nebula confirms that hosting is inactive (including after a confirmed refund),
Quasar clears the connector credential and readiness health. It retains the panel
name, enrollment ID, installation proof, local proxy proof and completed setup.
A later authenticated active enrollment response can supply the credential again;
fresh matching connector/worker health is still required before showing the
dashboard as ready. Refund processing and billing policy remain Nebula-owned.
Installation-authentication failure or a missing enrollment instead disconnects
the installation and requires relinking through the existing setup flow.

Bootstrap also acts on authenticated heartbeat **401/403**: it stops its own frpc
process and records unhealthy local connector status. Before any start/restart,
including after a launcher restart with an old credential, a successful heartbeat
is required. Bootstrap re-reads enrollment after awaited startup work; a late
positive heartbeat cannot restore a cleared credential, and a late denial never
rewrites a newly activated enrollment. Only the worker writes enrollment state.
Administration/billing-notice synchronization follows the access decision, so an
advisory synchronization failure cannot retain already-revoked authority.

These are authenticated **polling paths**, not an inbound callback or instant
push. Both loops normally check every **10 seconds**, with non-overlapping work.
The worker's Nebula client permits **15 seconds per request**, including its
separate administration synchronization. Bootstrap permits **3 seconds per local
probe** (two probes), **8 seconds for the remote heartbeat**, and waits up to
**5 seconds** after terminating its connector. Those operations, provider-side
refund processing, disk work and scheduling can extend the elapsed time beyond
one check interval. A timeout/5xx response does not itself erase enrollment proof
or prove a refund; a new connector still cannot start without a successful check.

Clearing the credential also invalidates existing hosted RTC sessions through
their current installation check, normally run every **one second**; in-flight
checks and cleanup add time. Independently, RTC asks Nebula to renew entitlement
every **30 seconds**, with a **5-second** request deadline, and cannot extend its
**120-second monotonic lease** through an outage. The existing documented
**130-second** forwarding bound is measured from the start of the last successful
renewal request under normal scheduling, not from a refund button click. See
[RTC authorization and lifetime](QuasarWebRtc.md). Local HTTP access, game servers
and supervision remain independent throughout.

**URL paths are not browser-origin isolation.** Cookie names/paths and server
permissions do not isolate arbitrary customer-controlled scripts from the portal
or other panels. The operator explicitly accepts this risk and chose open signup
without customer preapproval, using retrospective suspension and credential
revocation. These controls cannot undo previous script activity. See
[Nebula's operating decision](https://github.com/CometWorks/nebula/blob/main/docs/architecture.md#shared-origin-operating-decision).

## Browser dashboard and framework cache

The first visit downloads the dashboard runtime. Later visits can reuse files retained in the browser cache. The startup bar tracks the dashboard download in stage 1 and starts the dashboard in stage 2. Hosted connections use the HTTPS tunnel immediately and try an authenticated STUN-only WebRTC connection in the background. The connection indicator shows when the direct path is ready. New SDK requests and transfers then use that path. An upload or download already in progress keeps its original path. If it fails, check its result before retrying. Local and self-hosted sessions use the same browser UI over HTTP(S).

Nebula applies its aggregate 20 Mbit/s tunnel limit to bulk data in both directions. Direct transfers bypass this limit. Direct connections need the hosted panel's UDP port open to the internet; without it, browsers whose STUN result the server cannot reach stay on the tunnel. Tunnelled SDK calls reuse their session tokens for up to a minute (refreshed once after a stale antiforgery rejection), and a failed direct attempt retries after 30 seconds, doubling to five minutes. UI operations that change worker or game state still wait for a response from Quasar. The initial page and sign-in use the panel URL.

For an approved Linux release, set the worker environment variable `QUASAR_NEBULA_RELEASE_SHA256` to the 64-character lowercase SHA-256 of the installed release archive. Nebula must have independently approved that archive. Quasar uses integrity metadata from the worker's own build to fetch matching binary runtime resources without cookies from `/_nebula/releases/<digest>/_framework/<filename>`. If the release is missing, retired, or fails integrity, it requests the panel copy with the same integrity. Without a pin, the browser requests its assets from the panel. Loader modules, plugins, and tenant data keep panel-scoped URLs. Changing releases or rolling back uses the complete worker package and its matching browser assets.

## Local files and recovery

`HostedPanel/` sits under the Quasar install/data root. It contains
`enrollment.json` (installation proof, connector credential and local proxy
proof), `direct-port.json` (the direct connection port and its last check),
private generated `frpc.toml`, exported public trust roots and a verified
frpc 0.71.1 download. The connector supports Linux x64 and Windows x64. Archives
come from the official upstream release and are checked against pinned SHA-256
values; the upstream Apache 2.0 license is preserved alongside the binary.
The TLS trust bundle is mandatory: frp otherwise does not verify server
certificates merely because TLS is enabled.

The directory uses owner-only permissions on Unix. Windows restricts it to the
running identity, SYSTEM and Administrators. Run Bootstrap and the worker under
the same service identity. Back up this directory as sensitive data and protect
backup archives. A copied secret restores the same identity; this is not TPM
attestation or clone prevention. Run only one restored connector per enrollment.

Unreadable/corrupt hosted state disables hosted enrollment, preserves the file
for recovery and leaves local Quasar running. Restore its private backup before
changing setup. Bootstrap retries unavailable connections; a previous process
lease is checked by PID, start time and executable path before retiring a
connector left by a launcher crash. The launcher stops its connector on shutdown.
A live Windows install, actual Steam callback, Entity Viewer session and update
cutover still require deployment acceptance testing.


## Billing and installation management

All configured Steam administrators share one Nebula panel. Quasar sends its
current Steam admin mappings through the private installation proof every ten
seconds, including while waiting for payment. Nebula expires management authority
after two minutes without a current snapshot. Browser claims and local roles do
not grant platform super-admin/free-enrollment rights. Trusted-network or other
provider sessions can run setup, but Nebula membership uses configured Steam IDs.
**Manage Nebula hosting and billing** on Security or the ready wizard opens the
account page for the signed-in Steam identity.

One payer controls the subscription, renewal and billing details. Other current
admins can manage the installation and choose **Request billing transfer to me**.
The payer reviews the durable request in Nebula, then approves or declines it.
Requests expire after seven days. Approval rechecks authorization, stops the old
subscription without refund or proration, and preserves verified paid access.
The incoming payer uses fresh checkout with their own billing details and payment
method after that paid period ends. They must complete checkout to continue
hosting at that point; no overlapping subscription or inherited card is created.
Historical invoices stay private to the old payer and refunds/disputes still
reconcile. Returning from Checkout never proves payment.

Billing requests and results appear in Quasar's notifications and use existing
Steam browser push subscriptions when enabled. Quasar must be running and the
browser must have granted notification permission. Enable push on
**Notifications** through the hosted URL to subscribe that browser under this
panel's scope; a local-origin subscription is separate. Existing subscriptions
can deliver targeted billing notices even after the payer loses local roles.
Trusted-network push subscriptions do not receive Steam billing notices.
The fixed billing link opens Nebula's separately authenticated account page.
Delivery is best-effort; review pending requests there if push is disabled.
Automated scope, icon, click, targeting and receipt checks pass, but a real browser
receiving Web Push through the live Nebula URL remains an acceptance test.

To move or reinstall Quasar, choose the **same public panel name** in the new
installation's hosted setup. Follow its Steam link and explicitly confirm
replacement. The current payer can do this even if the old deployment is offline
or the founding payer has changed; a currently verified administrator can also
replace it. Confirmation revokes the old connector, deletes previous registration
records and health, and drops the old deployment's admin roster atomically.
The public URL, subscription, payment details and paid dates stay linked to the
same panel. The new deployment publishes its own administrators. This moves
hosted registration only: game servers, worlds and local settings remain where
they were and are not deleted or migrated.

The account page can also disconnect an installation; that action does not cancel
renewal. Manage billing separately. Quasar clears revoked local enrollment
credentials so an administrator can start fresh pairing. Automatic hardware
attestation and public-name renaming are not implemented. Deploy the matching
Nebula manager before this Quasar update.

## Hosted push acceptance check

Automated tests cover the worker scope, icon/click URLs, targeted notices, receipt
persistence and generic HTTP transport. To verify real browser delivery:

1. Open `https://dash.se-servers.net/<panel-name>/notifications` with a Steam admin
   session in a browser that supports Web Push. Enable notifications and grant
   permission. Confirm the worker and subscription belong to `/<panel-name>/`.
2. In a second administrator's Steam session, open Nebula and request billing
   ownership. Within the polling/delivery interval, confirm the payer's subscribed
   browser receives **Nebula billing update**, including with the panel tab closed.
3. Click it and confirm it opens `https://dash.se-servers.net/account` and requires
   the correct Steam identity to approve. A third account cannot approve it or
   read private billing information.
4. Decline the request and check the targeted result and durable account state.
   Repeat with browser permission disabled: the request remains reviewable in
   Nebula and other Quasar notifications still use the panel prefix.

Use isolated sandbox billing for approval/payment tests. No completed provider
payment, real push delivery or live deployment is implied by automated checks.
