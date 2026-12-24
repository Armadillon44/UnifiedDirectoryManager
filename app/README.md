# Unified Directory Manager

A native Windows desktop tool for managing **on-premises Active Directory**, **Entra ID** and
**Exchange Online** from one window — a modern take on the classic "Active Directory Users and
Computers" (ADUC) snap-in, plus features ADUC lacks: reusable **new-user templates**, a GUI
**advanced search**, **bulk edits**, repeatable **scenarios**, and cloud group and mailbox
management.

Built with WPF on .NET 10. Ships as a self-contained single-file `.exe` for **win-x64** and
**win-arm64** (Windows 10 and 11).

This file is the user guide. **Help ▸ View README** shows it inside the app, so it is readable with
no internet connection.

## Key points

- **No domain join required.** Every operation binds with the **domain FQDN + credentials you enter**
  — never the machine's own domain context or the signed-in Windows identity. This works from
  **Entra-joined-only** machines as long as the client has network line-of-sight to a domain
  controller. Enter a DC **hostname or IP** directly; DNS-SRV discovery is an optional best-effort
  convenience that simply does nothing if corporate DNS isn't reachable.
- **Friendly names everywhere, real attribute names under the hood.** The UI shows "First name",
  "Office", "Proxy addresses"; all reads, writes, filters, and columns use the true
  `lDAPDisplayName` (`givenName`, `physicalDeliveryOfficeName`, `proxyAddresses`). DN-valued
  attributes (manager, member-of, members, direct reports) resolve to display names — never raw DNs.
- **Writes are always confirmed.** Editing attributes, changing group membership, creating users,
  enabling/disabling accounts, and bulk changes each show a friendly-name preview/diff before
  committing. Bulk operations report per-object success/failure and never abort the batch on a
  single failure.
- **Each object is reached through the service that actually owns it.** On-prem objects go through
  LDAP, Entra security and Microsoft 365 groups through Microsoft Graph, and mailboxes and
  distribution groups through Exchange Online. This is not an optimisation — Graph refuses the
  Exchange-owned kinds outright, and Exchange rejects every write against an object synced from
  on-premises AD. Where a change has to be made somewhere else, the app says where instead of
  failing at the service.
- **Credentials** are stored (optionally) in the **Windows Credential Manager** under
  `UnifiedDirectoryManager:<domain>` — per Windows user, encrypted at rest by the OS. View them with
  `control /name Microsoft.CredentialManager`.
- **Where data is stored:** being a self-contained exe only bundles the .NET runtime — it does not
  change where user data goes. Settings (`settings.json`), templates, saved searches, scenarios and
  logs all live under `%APPDATA%\UnifiedDirectoryManager\` (your roaming profile), and credentials in
  the Windows vault. The exe is portable; your data follows your Windows profile.

## Connecting and signing in

Everything is configured from **File ▸ Settings…**, which has four tabs: **On-prem AD (LDAP)**,
**Cloud (Entra ID)**, **Entra Connect** and **Logs**. The same dialog opens from the **Connect…**
button on the yellow "not connected" bar.

The on-prem bind and the Entra sign-in are independent, and the app is usable with either one alone:
with no on-prem bind you still get the cloud sections, and with no Entra sign-in you still get the
whole AD tree. **Exchange Online is not independent** — it takes its access token from the Entra
sign-in, so it needs one.

### On-premises Active Directory

1. **Domain (FQDN)** — e.g. `corp.example.com`.
2. **Primary DC (host/IP)** — required on Entra-only clients. **Discover** will try DNS-SRV and fill
   this in if your client can reach the domain's DNS.
3. **Fall-back DCs** — optional, one per line; tried in order after the primary.
4. **Username** — `DOMAIN\user` or `user@domain` — and **Password**.
5. Optionally **Use LDAPS (port 636)**, **Ignore cert errors (insecure)**, and **Save credentials in
   Windows Credential Manager**.

LDAP binds use Kerberos/NTLM with **signing & sealing** by default; LDAPS is available as an option.
**Reconnect** on the same tab rebinds to a different domain controller without restarting the app.

### Entra ID (cloud)

The **Cloud (Entra ID)** tab takes a **Tenant ID** (GUID or tenant domain) and a **Client ID** from
an Entra app registration — a **Mobile & desktop** platform with the redirect URI
`http://localhost`. **No client secret is used**; **Sign in…** opens your system browser.

The app requests these delegated permissions:

- `User.ReadWrite.All` — read, edit, enable/disable and revoke sessions for cloud users
- `Group.ReadWrite.All` — read and edit cloud groups and their membership, and rename them
- `Organization.Read.All` — licence (SKU) information, and the tenant's verified domains (checked when a
  rename changes a synced user's UPN to another domain)
- `Device.Read.All` — the Devices list
- `UserAuthenticationMethod.ReadWrite.All` — issue a Temporary Access Pass

The sign-in is cached, so it survives a restart until you press **Sign out**.

### Exchange Online prerequisites

Exchange **borrows its access token from the Entra sign-in**, so signing in to Entra ID is a
prerequisite for every Exchange feature. Mailbox and distribution-group work then runs
**out-of-process** through the machine's PowerShell 7 and the Exchange Online module — the app does
**not** bundle PowerShell. That separation is deliberate: the Exchange module ships its own copies of
the Microsoft identity libraries that clash with the Graph SDK's newer ones inside a single process.

On each machine that will use Exchange features:

1. **PowerShell 7 (`pwsh`)** installed. The app looks for
   `%ProgramFiles%\PowerShell\7\pwsh.exe` and otherwise relies on `PATH`.
2. The **`ExchangeOnlineManagement`** module, e.g.
   `Install-Module ExchangeOnlineManagement -Scope CurrentUser` (or `AllUsers`).
3. In Entra, the app registration granted the **delegated `Exchange.Manage`** permission on *Office
   365 Exchange Online* with **admin consent**. The REST-API `Exchange.ManageV2` permission is **not**
   sufficient. After granting it, sign out and back in so the token is reissued with the new scope.
4. An Exchange RBAC role on the signing-in admin. **They differ per operation:**
   - **Reading** mailboxes and distribution groups — **Recipient Management** (or Exchange
     Administrator).
   - **Changing a distribution group**, its membership or its settings — additionally
     **Organization Management**, or the **Security Group Creation and Membership** role. Those
     writes pass `-BypassSecurityGroupManagerCheck`, because a group's owner is usually a role group
     that no individual is a "manager of", and without it every edit fails for a reason unrelated to
     the edit.
   - **Creating** a distribution list or mail-enabled security group — the **Distribution Groups**
     role. Recipient Management does not carry group creation.

If `pwsh` or the module is missing, or a role is, the app tells you on first use — none of it is
discoverable before then, which is also why the Exchange section stays visible in the tree even when
Exchange is not set up. The first mailbox look-up per session takes a few seconds while the session
is established, then it is reused.

An RBAC refusal keeps **Exchange's own wording** and appends a hint, rather than replacing it with a
fixed sentence naming one role. A tenant policy rejection reads a lot like a permissions error, and
it has to reach you verbatim to be diagnosable.

## The window

- **Left** — the directory tree. It holds, top to bottom: **Favourites** (only when something is
  pinned), the domain root with its OUs and containers (lazy-loaded on expand), **Entra ID (cloud)**
  with Users / Groups / Devices, and **Exchange Online** with Mailboxes / Distribution groups. The
  two cloud roots appear only while you are signed in to Entra ID. Drag objects from the list onto an
  **OU or container** here to move them; cloud nodes are not drop targets, because they have no
  distinguished name to move anything into. *(Fixed in 2.3.6: dragging a multi-selection moved only the
  row under the cursor. WPF collapses a multi-selection to the clicked row on mouse-DOWN — unlike
  Explorer, which waits for mouse-up — so by the time a drag started, one row was left. The selection
  is now taken at the press.)*
- **Center** — the object list. Which toolbar you get depends on which section you are in.
  - **On-prem:** a Users / Computers / **Groups** / All filter, **Include sub-OUs**, a quick-filter
    box, **header-click sorting**, and a **"Columns ▾"** chooser (friendly labels; choices persist
    across restarts). Columns include name, logon, display name, first/last name, manager, employee
    ID, title, department, email, office, city, state, country, **Group type** (e.g. *Security ·
    Global*) and more. **Disabled accounts are greyed and italicised.** A sortable **Status** column
    shows Enabled/Disabled. Multi-select feeds Bulk Edit and **Add to Groups**.
  - **Cloud (Entra and Exchange):** a **Search** box that queries the service itself, a **Show:**
    drop-down of per-list filters, a **Filter:** box that narrows the rows already loaded,
    **Columns ▾**, and **Export loaded… / Export all…**.
- **Right or bottom** — the detail pane, docked with **View ▸ Toggle Pane Dock (Right / Bottom)**.
  On-prem objects get the tabbed edit pane; cloud objects get the cloud detail pane.
- **Bottom** — a status bar showing the connection, the last message, and the active list's own
  status line (including a capped Exchange list saying so).
- A yellow bar appears across the top when on-prem AD is not bound, with a **Connect…** button. The
  app stays usable for cloud work while it is showing.

**Double-click any row** (or **Action ▸ Properties…**) to edit that object in its own window;
multiple editor windows can be open at once. The list refreshes automatically after edits, so
disabling a user immediately greys it.

Right-clicking the on-prem list offers **Properties…**, **Enable / Disable / Unlock account(s)**,
**Add to groups…**, **Copy user…**, **Copy groups to user…** *(2.3.3.)*, **Save as template…**,
**Move to OU…**, **Bulk edit…**, **Export members to CSV…**, **Append members to CSV…**,
**Run scenario**, and **Delete…**.

### The edit pane (on-prem objects)

The header carries **Save**, **Reload**, and for users **Enable**, **Disable**, **Reset Password…**
and **Unlock**; users and groups also have **Rename…** *(2.3.10)*, described under
[Renaming users](#renaming-users) and [Groups](#groups-create-rename-modify-delete). Tabs adapt to the object:

- **Users:** General, Account, Address, Organization (with a **Manager** picker), Email (`mail` +
  proxy addresses), Member Of, Attribute Editor, plus **Cloud** and **ExOL**. The Account tab shows a
  read-only **Lockout status** line.
- **Groups:** General (including **Group scope**, **Group type** and a ***Managed by*** picker),
  **Members**, Member Of, Attribute Editor, plus **Cloud**.
- **Computers:** General, Member Of, Attribute Editor, plus **Cloud**.

The **General** tab also shows the object's **Location (OU)** with a **Move…** button, and its
*protect object from accidental deletion* flag.

**Cloud** is offered on every user, group and computer, and **ExOL** on every user — the tab being
there says nothing about whether a cloud counterpart exists. The **Cloud** tab has a **Look up in
Entra ID** button (a user is found by SID first, then UPN, *2.3.10*) and then shows the *same* cloud detail pane the Entra section shows, so the on-prem
and cloud views of one person cannot drift apart. The **ExOL** tab is the mailbox actions control
described under *Exchange Online* below. Neither fetches automatically — the first cloud or Exchange
call of a session is slow enough that it has to be asked for, so it is the lookup, not the tab, that
tells you whether there is a counterpart at all.

## Menus

*(2.3.3.)* The menu bar is **File / Action / View / Tools / Help**, laid out the way ADUC and every
other MMC snap-in lay one out — so if you know where something is in Active Directory Users and
Computers, you already know where it is here. **Every command in the app is on it.** If something can
be done, it has an entry, even where right-click is the faster way to do it. An entry that does not
apply to what you have selected is **greyed out rather than hidden**, so the menus stay a complete
list of what the app can do.

- **File** — writes out **the list you are looking at**: Export List to CSV… in the AD view, or
  **Export Loaded to CSV…** and **Export All to CSV…** in the cloud view (the page already fetched,
  versus everything behind it). Then Settings… and Exit.
- **Action** — everything you can do **to what you have selected**, and the only menu you need for
  that. It opens with a **New** submenu (User…, Bulk Create Users…, Group…, OU…), then:
  Properties… | Enable / Disable / Unlock Account(s), **Reset Password…** | Copy User…, Copy Groups
  to User…, Save as Template… | Add to Groups…, Move to OU…, Rename…, Bulk Edit… | Export Group Members to
  CSV…, Append Group Members to CSV…, Run Scenario on Selected | Delete Selected….
  **In the cloud view the same menu shows the cloud vocabulary instead**: New ▸ Cloud Group…,
  Properties…, Enable / Disable Account(s), Revoke Sessions. Items a cloud object cannot have — there
  is no lockout in Entra to clear — are not listed there at all.
- **View** — Refresh, Toggle Pane Dock (Right / Bottom), then two submenus that act on **the folder
  selected in the tree** rather than on the list: **Favourites** (Pin to Favourites / Unpin from
  Favourites / Move Up / Move Down) and **Selected Folder** (Properties… / Delete OU…).
- **Tools** — Advanced Search…, Entra Connect Delta Sync…, **Sign in to Entra ID…**, Manage
  Scenarios…, **Deleted Objects…**, User Templates…. Finding things, and managing the app's own
  machinery.
- **Help** — View README…, View Log File…, Open Logs Folder, About Unified Directory Manager….

### The toolbar is yours

*(2.3.3.)* **Right-click the toolbar ▸ Customise Toolbar…**, or **View ▸ Customise Toolbar…**, to
choose what is on it. Pick from the list on the left, **Add** it, and use **Move up** / **Move down**
to arrange it. **— separator —** can be added as many times as you like, to group buttons. **Reset to
defaults** puts back the toolbar the app ships with. Nothing changes until you press **Save**.

Your layout is **per-user**, kept with the rest of your settings, so it follows you between
workstations rather than belonging to the machine.

Two things worth knowing:

- **Everything offered is also in the menus**, so removing a button never removes the only way to do
  something. That is deliberate, and the build refuses to add a button that would break it.
- Items marked **(on-prem view)** or **(cloud view)** only appear in that view, the way the toolbar
  has always behaved. They are not missing; they do not apply.

You cannot remove the last button. An empty toolbar is stored the same way as “I have not customised
anything”, so emptying it would simply bring the default one back.

### Keyboard shortcuts

*(2.3.3.)* The app had none before this, so the habits people arrive with from ADUC failed silently.
The menus now show these beside the item, so you can learn them without being told:

| Key | Does |
|---|---|
| **F5** | Refresh the list |
| **Ctrl+F** | Advanced Search… |
| **Ctrl+N** | New User… |
| **F1** | This guide |
| **Del** | Delete the selected objects (with the usual confirmation) |
| **Alt+Enter** | Properties of the selected object |
| **Ctrl+C** | Copy a list *(2.3.8)* — see below |

**Del** and **Alt+Enter** work when the object list has focus — click a row first — which is how
Explorer and ADUC behave. Delete deliberately does nothing while you are in the tree or typing in a
box, so it cannot act on something you are not looking at. **Ctrl+N** and **Ctrl+F** do nothing in the
cloud view, because they are on-prem operations.

*(2.3.8.)* **Ctrl+C copies any list** — a group’s members, a user’s groups, direct reports, the object
lists, search and picker results. Click in the list first. It copies the **selected rows**, or the whole
list when nothing is selected; **Ctrl+A** then **Ctrl+C** copies everything. The text is tab-separated
with a header row, so it pastes as a table into Excel, Teams or an email, and it has the columns the
list is showing, in the order shown. A filtered list copies what is on screen.

Two lists behave slightly differently. The **cloud** object lists (Entra users, groups, devices) select one
row at a time — their checkboxes are for picking several — so Ctrl+C there always copies the whole
list. And the on-prem **Member Of** tab keeps its own copy, as before, with the Copy button beside it.

**If you are upgrading from 2.3.2 or earlier, the Edit menu is gone.** Everything that was in it is in
**Action**, along with the creates that used to be in File and the four things that were only ever on
right-click. The rule to carry: **File** is about the list, **Action** is about the selection, **View**
is about the tree, **Tools** is about finding things and about the app itself.

*(2.3.3.)* **Refresh** was in File, in View and on the toolbar; it is now in View and on the toolbar,
where you are already looking at the thing being refreshed. **View Log File…** and **Open Logs
Folder** were in File *and* in Help, word for word; Help keeps them. A command that appears in two
menus does not become easier to find — it just means neither menu is the answer to "where does this
live?".

*(2.3.3.)* **Reset Password…** is in **Action** as well as on the edit pane. It works on **one** user
at a time and is greyed out otherwise: every reset produces a secret that has to reach a different
person, which is a different job from ticking a box on fifty accounts.

*(2.3.3.)* Labels no longer change between surfaces. The toolbar button, the menu item and the
right-click entry for one command now use one wording: what was **Templates…** on the toolbar and
**User Creation Templates…** in the menu is **User Templates…** in both. A right-click entry may drop
words the gesture already supplied — **Delete…** rather than **Delete Selected…** — but never swaps in a
different word, which is what **Modify…** (menu: *Open Selected…*, cloud list: *Properties…*) was
doing. All three now say **Properties…**.

## Favourites

*(2.3.3.)* Everything here is also on the menu bar under **View ▸ Favourites** (Pin to Favourites /
Unpin from Favourites / Move Up / Move Down) and **View ▸ Selected Folder** (Properties… / Delete OU…), acting on whichever
folder is selected in the tree. Creating one moved to **Action ▸ New ▸ OU…** with the other
creates. Before that these were reachable only by right-clicking a tree node, so an
operator who never tried that gesture had no way of knowing favourites existed at all.

*(New in 2.3.0.)* Pin the containers and searches you use constantly to a **Favourites** row at the
top of the tree, so they are one click away instead of a drill-down.

- **Pin a container** — right-click an OU, a container or the domain root and choose
  **Pin to Favourites**, or use **View ▸ Favourites ▸ Pin to Favourites**.
- **Pin a saved search** — open **Tools ▸ Advanced Search…**, select a search in the *Saved search*
  combo, and press **Pin**. The button reads **Unpin** when the selected search is already pinned,
  and is disabled until you select one. Save the search first: the pin stores its **name**.
- **Reorder** — **Move up** / **Move down** on a pinned row's own right-click menu. New pins are
  appended; the order you set is what is stored.
- **Unpin** — **Unpin** on the pinned row. It removes the shortcut only. The OU or search itself is
  untouched.

**A favourite is a reference, not a copy.** It stores the distinguished name, or the saved search's
name, and resolves it at the moment you click it. Nothing about the target is copied into the pin,
so nothing can go quietly stale — and **editing a saved search changes what its pin does**, which is
almost always what you want.

Some consequences worth knowing:

- **Pins are kept per domain**, keyed on the domain FQDN. A distinguished name only means something
  in the domain it came from, so one global list would show entries that fail the moment they are
  clicked. Connecting to another domain shows that domain's pins; the first domain's are still there
  when you go back. A saved search pinned in one domain is pinned only there — the search itself is
  untouched, and can be pinned again in another domain.
- **Favourites need an on-prem connection.** There is no Favourites row and no Pin button in a
  cloud-only session, because there is no domain to scope the pins to.
- **The Entra ID and Exchange Online sections are deliberately not pinnable.** They are already
  top-level and one click away, so a pin would only be a second route to the same place. Individual
  users, groups and computers are out of scope as well.
- **A pin whose target is gone is greyed with a ⚠ and left in place** for you to unpin, with a
  message saying so. It is not removed automatically: a domain controller being briefly unreachable
  is not evidence that an OU no longer exists, and a silently shorter list is not something anyone
  notices in time to object. The check happens when you click the pin, not when the tree is drawn,
  so a dead pin looks normal until it is used.
- **Renames do not follow.** A rename changes the distinguished name, so a renamed OU reads as
  unavailable rather than following the rename. Unpin it and pin it again.
- **A favourite shows the leftmost part of the stored DN** (so `OU=Sales,DC=contoso,DC=net` reads
  `Sales`), or the saved search's name. Favourites cannot be renamed.

Pins are written to `settings.json` immediately on every change — a pin lost to a crash is one you
have to notice was lost.

## Finding objects

The list's **Filter:** box narrows what is already loaded. **Include sub-OUs** widens a container
load to everything beneath it.

### Advanced search

**Tools ▸ Advanced Search…** builds conditions from friendly attribute names and an operator (equals
/ contains / starts-with / present / …), combined with **Match ALL conditions** or **Match ANY
condition**. Set a **Scope**, add one or more OUs under **Search in:** with **Add OU…** (leave it
empty to search the whole domain), or tick **Use raw LDAP filter (advanced)** and type the filter
yourself. The **Effective filter** box always shows exactly what will be sent.

Results land in the list pane behind a green **🔍 Search results** banner with a **Clear search**
button. Multi-select rows there and run **Bulk Edit** to set attributes, enable/disable, or
add/remove group membership across everything selected.

### Saved searches

The bar at the top of the same dialog stores searches by name: type into **Save current as:** and
press **Save**, then **Load** or **Delete** them later from the *Saved search* combo. **Pin** puts
the selected one in Favourites. **Export…** writes one out as a file and **Import…** reads it back,
which is how a search reaches someone else's copy of the app.

Saved searches are JSON files in `%APPDATA%\UnifiedDirectoryManager\Searches`.

## Editing objects

All edits across the tabs are batched and shown in a confirmation diff when you click **Save**.

*(2.3.9.)* **That now includes group changes.** Adding and removing groups on **Member Of**, members on a
group's **Members** tab, and **Direct reports** wait for **Save** like every other edit, and the confirmation
lists property and membership changes together. Until then each row says what will happen — **Adding
(unsaved)** in green italics or **Removing (unsaved)** in grey italics, with a **Pending** column. Removing a
row that is still "Adding" cancels the add; adding a group that is "Removing" takes the removal back;
**Reload** discards all of it.

This fixed real data loss. A group change used to write at once and then reload the whole pane, quietly
throwing away any property you had changed but not saved. ADUC's Member Of tab has always waited for
Apply; this matches it.

On **Save**, properties are written first. If that fails nothing else is attempted, and every change stays
on screen to try again. Membership changes are then written one at a time — a refused one does not stop
the rest, and the error names what did not go through. **Enable, Disable, Unlock, Reset password** and
**Move** still act immediately, but no longer wipe what you have not saved.

*(2.3.9.)* **Unsaved changes are never discarded silently.** Clicking a different object in the list, or
closing an editor window or the app, with unsaved changes asks **Save / Discard / Cancel** and lists what is
pending. Cancel — or Esc — keeps you where you were. Browsing to another OU, or the object moving out of the
list, leaves the edits in the pane rather than asking, because nothing is lost by keeping them there.
Moving, or running a scenario on, the object being edited asks first too.

*(2.3.11.)* **You can keep a log of a save.** The Save confirmation has a **Save a log of these changes**
checkbox, unticked to begin with. Tick it and, once you confirm, you choose where to save the file; it opens
on the operation log folder (**Settings ▸ Logs**, or the standard one). See
[A log of the changes](#a-log-of-the-changes).

*(2.3.9.)* **You can see when it is working.** While the pane saves, loads, or runs Enable, Disable, Unlock,
Reset password or Move, a moving bar appears under the buttons saying what it is doing, for example
"Removing from cloud group Sales-Team… (2 of 5)". Cloud and Exchange changes take a few seconds each, and
with nothing on screen the app looked hung. Until the work finishes the pane is disabled and shows a busy
cursor, because a save reloads the object when it is done and anything typed meanwhile would be replaced.
**Member Of** shows "Loading cloud groups…" while a user's cloud groups are still being read, because until
then the list is missing them. Clicking another object while a save is still writing waits for the save to
finish instead of asking about changes that are already on their way. The empty pane now says "Select an
object…" when nothing is selected and "Loading…" while an object loads; the first hint had never displayed.

- **Attribute Editor** — single-valued attributes edit inline; multi-valued ones (e.g.
  `proxyAddresses`) open a values editor via **Edit…**. Read-only and system attributes are disabled.
- **Country picker** — the Address tab has a searchable dropdown of the full ISO 3166-1 list.
  Choosing a country sets `co` (name), `c` (two-letter code) and `countryCode` (numeric) together,
  matching ADUC.
- **Password options** *(2.3.7)* — the Account tab has **Password never expires** and **User cannot
  change password**, as in ADUC. They sit side by side but are stored in completely different places:

  | Option | Stored as |
  |---|---|
  | Password never expires | the `DONT_EXPIRE_PASSWORD` flag (`0x10000`) in `userAccountControl` |
  | User cannot change password | a **permission** on the account: deny ACEs for the *Change Password* right on **Everyone** and **SELF** |

  The second is not a flag, though it looks like one. `userAccountControl` does have a matching bit
  (`0x40`), but Microsoft documents it as **not assignable by writing userAccountControl** — it only
  reports the permission. A tool that wrote the bit would appear to work and change nothing.

  Three things worth knowing:

  - **Only the one flag changes.** "Password never expires" reads `userAccountControl` fresh at save time
    and flips one bit. It does not write back the value from when you opened the account, so a disable
    or a smartcard requirement set elsewhere in the meantime is left alone.
  - **It denies *Change* Password, not *Reset* Password.** Change is what a user does with their old
    password; reset is what an administrator does. You can still reset the password of an account set
    to "cannot change".
  - **If they cannot be read, they cannot be changed.** Both boxes are disabled with a red note rather
    than shown unticked. Unticked is a real value, so a failed read that looked like "no" would let a
    Save clear a setting the account actually has. Reading the permission needs read access to the
    account's security descriptor; without it, both boxes are disabled together.
- **Account expiration** — the Account tab has a "Never expires" checkbox plus a date picker and a
  24-hour time box. Saving writes `accountExpires` (an INTEGER8 FILETIME) via an LDAP modify;
  "Never" stores `0`.
- **Reset password / unlock** (users only) — enter or **Generate** a new password, twice to confirm,
  optionally requiring a change at next logon and/or **unlocking** the account in the same step. The
  reset tries ADSI `SetPassword` first and falls back to writing `unicodePwd` over the sealed
  channel, so it works without LDAPS. Unlock writes `lockoutTime = 0`. The new password is **never
  written to the log**.

### A log of the changes

*(2.3.11.)* Every save dialog has a **Save a log of these changes** checkbox: the Save confirmation in the
edit pane and its pop-out windows, the **Save / Discard / Cancel** prompt for unsaved changes, the Save
confirmation on a cloud object's properties, and **Bulk Edit**. The log is laid out like a scenario's operation log:

```
Unified Directory Manager — Change Log
================================================================
Object   : Jane Doe (User)
           CN=Jane Doe,OU=Staff,DC=contoso,DC=net
Saved by : CONTOSO\admin (Active Directory)
Saved at : 2026-12-24 10:05:20

=== Properties ===
    1. Changed Job title (title)
         Before : Buyer
         After  : Senior Buyer
    2. Cleared Office (physicalDeliveryOfficeName)
         Before : HQ
         After  : (not set)

=== Group memberships ===
    3. Added to group Marketing (On-prem)
         CN=Marketing,OU=Groups,DC=contoso,DC=net
    4. ✗ FAILED — Remove from group All Staff (Exchange)
         allstaff@contoso.com
         Reason : …

----------------------------------------------------------------
Summary  : 3 succeeded, 1 failed.
```

- **Each change shows the value it replaced**, so the log also says how to put it back. Groups, members and
  managers are given by name with their DN, address or ID. Dates and group types are written out in words.
- **It records what happened, not what was asked for.** A refused change is listed as failed, with the
  reason. If the properties are refused, the log is still written and lists the group changes that were never
  attempted. It doesn't claim that nothing was saved in that case, because AD stores a few attributes
  separately from the rest: reload the object to see its values.
- **"Before" is what the app read when it loaded the object.** If someone changed the object elsewhere in the
  meantime, that value is not the one shown.
- **Password-type values are never written.** An attribute such as a LAPS password shows as "(not recorded)".
- If you close the file dialog, the app asks whether to save without a log. **Cancel** goes back with your
  changes still on screen and nothing saved. A log that can't be written is reported and never undoes a save.

**In a bulk edit** the changes are listed once at the top, then each object has its own block with the values
it had, and the summary counts objects. To say what was replaced, the app reads each object just before
changing it, so a bulk edit with a log takes a little longer than one without. An object that already had the
value, or was already in the group, says "No change needed". If an object can't be read first, it is still
changed and its log says "(could not be read)".

Enable, Disable, Unlock, Reset password, Move and Rename have their own confirmations and don't offer the log.

## Renaming users

**Rename** *(2.3.10.)*: select one user and use **Action ▸ Rename…**, **Rename…** on the row's right-click
menu, or the **Rename…** button in the edit pane. A synced user in the Entra ID list, and a mailbox in the
Exchange Online list, have a **Rename…** button too. Every name of a synced user is mastered in Active
Directory, so the dialog follows the user there by its SID. A cloud-only user can't be renamed here.

By default the dialog changes the **names only**: first name, last name, **full name** (the name in the tree)
and **display name**. The user notices nothing; they sign in and receive mail as before. The full and display
name follow the first and last name as you type, using the naming convention the user was made with (the
dialog picks the template whose logon-name pattern gives the user's current logon name; choose another if it
guessed wrong), until you edit one yourself.

Two more options, each usable on its own:

- **Change the logon name** changes the pre-Windows 2000 logon name and the user logon name (UPN), suggested
  from the new name. Ticking it ticks **Change the email address** too, because Microsoft recommends changing
  them together; untick that to keep the address.
- **Change the email address** changes the primary address without touching the logon names, for example
  after a name change where the user keeps signing in as before. The address is suggested from the new name.
  If the sign-in name and the address were the same until now, the dialog notes that they won't be after.

Type a logon name of your own and the UPN and address follow what you typed. The address list is planned
for you:

- the new address becomes the primary;
- each alias made from the old name gets a new-name twin at the same domain
  (`jane.doe@danner.com` gets `jane.smith@danner.com`);
- **Keep the old addresses as aliases**, ticked by default, keeps every replaced address so mail sent to it
  still arrives. Untick it to remove them; mail sent to a removed address is rejected, and the dialog warns;
- X500 addresses and aliases not made from the old name are left alone.

Changing the logon name affects the user: their OneDrive address changes (old links to it stop working),
Office and Teams need them to sign out and back in, the Authenticator app may show a second account, and
saved passwords or scripts that use the old name need the new one. The dialog says so, and suggests doing it
outside working hours, as Microsoft does.

**Before anything is written** the dialog checks the full name among the objects in the OU, the pre-Windows
2000 name (a user's can be at most 20 characters) in the domain, the UPN in Active Directory and Microsoft
365 (and, for a synced user, that its domain is verified in the tenant), and every new address in Active
Directory, Microsoft 365 and Exchange Online, never counting the user's own cloud copy as a clash. It warns
about a home folder, profile path or logon script named after the old logon name, which AD does not rename,
and about an account a service runs as. Then it lists every change and asks you to confirm.

Everything but the full name goes in **one** directory write, so a refusal changes nothing; the full name
follows as a second write. If that second write is refused, the dialog says the other names were changed
and the full name was not, and **Rename** again finishes only what is left. Templates that have the user as
their default manager, and scenarios that forward mail to the user, are updated. When an Entra Connect server
is set up the dialog offers **Sync now**. Every rename is written to the log with the old and new values.

**The cloud follows by SID.** The edit pane's **Cloud** tab, **Exchange** tab and cloud groups on **Member
Of** now find the user's cloud account by its SID first, and the UPN only after that. They keep working in
the minutes before a new UPN reaches Microsoft 365, when a lookup by UPN would report the user as not there.

## Organizational units

Right-click an OU or the domain root in the tree:

- **Create OU here…** — name, description, and *protect object from accidental deletion*.
- **Properties** — name, the distinguished name **and** the canonical name (both copyable),
  description, and the protection flag.
- **Delete** — behind a two-step guard: the menu item opens onto **Yes, I'm sure…**, and then a
  type-to-confirm phrase.

*(Fixed in 2.3.6.)* A deleted OU now leaves the tree. It used to stay, and clicking it asked the domain
controller for a distinguished name that no longer existed — which surfaced as a raw
`0000208D: NameErr: … problem 2001 (NO_OBJECT)`. The same applies to an OU deleted from
**advanced-search results**, which never refreshed the tree at all.

That error also reads in English now: **“That object no longer exists in the directory — it may have
been deleted or moved. Press F5 to refresh.”** The directory's own text is kept underneath rather than
replaced, because the `DSID` in it is what Microsoft support asks for.

> A node can still go stale if the OU is deleted **somewhere else** — in ADUC, or by a colleague —
> while your tree is open. Clicking it then says the above; **F5** refreshes the tree.

## Groups: create, rename, modify, delete

**Create** — right-click an OU (or the domain root) in the tree and choose **New Group Here…**, or
use **Action ▸ New ▸ Group…** and pick the OU with the **Browse…** button. The dialog takes the **group
name**, a **logon name** derived from it (editable; group names keep their case, spaces, and hyphens
rather than being flattened the way user logon names are), **Group scope** (Global / Domain local /
Universal), **Group type** (Security / Distribution), description, initial **members**, and *protect
object from accidental deletion*.

The group is created by the first write, so the follow-up steps (members, protection) are each
reported as a **warning** if they fail rather than being treated as a failed create — the group
exists either way, and the message says exactly which step didn't land. Adding the initial members is
one atomic LDAP modify, so a single member the group's scope forbids would drop them all; when that
happens they are retried one at a time, so the legal ones land and the warning can name the offenders.

**Modify** — the **General** tab exposes **Group scope** and **Group type** as dropdowns, plus a
***Managed by*** picker. Changing Global ↔ Domain local directly is rejected up front with an
explanation (Active Directory requires an intermediate hop through Universal), rather than being
sent to the directory to fail.

**Rename** *(2.3.10.)*: select one group and use **Action ▸ Rename…**, **Rename…** on the row's
right-click menu, the **Rename…** button in the edit pane, or the **Rename…** button on a cloud group's
properties. One dialog renames every kind of group, through whichever service owns it:

- **An Active Directory group**: its **group name** (the name in the tree), its **pre-Windows 2000
  name** and its **display name**. The last two follow the name as you type, as in ADUC, until you edit
  one yourself. Members, permissions and the link to Microsoft 365 are unaffected, because none of them
  depend on the name. A synced group's new name reaches Entra ID, Teams and Exchange Online at the next
  Entra Connect sync, so when an Entra Connect server is set up the dialog offers **Sync now** afterwards.
- **A synced group opened from the Entra ID or Exchange Online list** is renamed in Active Directory,
  since Microsoft 365 refuses changes to a synced group. The dialog says so.
- **An Entra security group**: its name, through Microsoft Graph.
- **A Microsoft 365 group or Team**: its name, through Graph. A naming policy for Microsoft 365 groups
  can add a prefix or suffix, so the dialog shows the name Entra actually set. The Team takes the new
  name; its SharePoint site address does not change.
- **A distribution list, mail-enabled security group or room list**: its name and display name together,
  through Exchange Online, so the address book shows the new name. Your organization's distribution group
  naming policy applies, and the dialog shows the name Exchange set.

**Also change the email address** (for mail-enabled groups) sets a new primary address, suggested from the
new name when the old address was made from the old name, and **keeps the old address as a secondary**,
so mail sent to it still arrives. Before anything is written the dialog checks that the new names and
address are free: in the OU and the domain for an Active Directory group, in Exchange Online, and in
Microsoft 365, where an address that clashes with a cloud-only object would otherwise be dropped by sync
without an error anyone sees. An Active Directory group is renamed in two writes, one for the names and
one for the name in the tree. If the second is refused the dialog says exactly that, and trying again
renames only what is left. Every rename is written to the log with the old and new values.

**Templates and scenarios find their groups by GUID** *(2.3.10.)*, so renaming or moving a group, in this
app or in ADUC, no longer drops it from them. Older templates and scenarios are upgraded when the app
connects to Active Directory, while their groups can still be found. A group that has since been deleted is
reported, never replaced by whatever group now has its old name.

**Delete** — select one or more groups in the list and use **Action ▸ Delete Selected…** or the row
right-click. The confirmation lists exactly what will be removed. Deleting **several** objects at once
additionally makes you **type the number of objects**; deleting a single one is one confirmation, with
no phrase — the dialog already names the one thing at risk. (An OU is the stricter case: a two-step
menu *and* a random type-to-confirm string, because deleting an OU takes everything inside it too.)

That confirmation also carries a **Save a record of each group (attributes + members) before
deleting** checkbox — offered only when the selection contains a group, and **ticked by default**.
Leave it ticked and each group is written to a **record** in the operation-log folder before anything
is deleted:

- `group-<name>-<timestamp>.txt` — every populated attribute, with distinguished names alongside the
  friendly names for `memberOf` / `managedBy` (a display name alone can't be restored).
- `group-<name>-<timestamp>-members.csv` — the full membership including each member's **DN**, which
  is what the pickers act on, so the membership can be re-added later.

If the member list can't be confirmed complete — LDAP can't distinguish "this group has no members"
from "you may not read this group's members", because the server omits the attribute in both cases —
the record is stamped with a warning in **both** files instead of recording an authoritative-looking
zero. A group whose record can't be written is **skipped rather than deleted** — a record you asked
for and did not get is not a reason to lose the group anyway.

Large groups are read correctly: Active Directory returns at most ~1500 values per attribute read and
renames the property (`member;range=0-1499`), so membership is walked range by range instead of
silently truncating.

## Group membership

Select a group and open its **Members** tab. **Add members…** opens a picker that searches users,
computers and groups; **Remove selected** takes out whatever is highlighted. *(2.3.9.)* Changes wait for
**Save**, then are confirmed and written to the group's `member` attribute — see **Editing objects**.

The same three buttons appear on an Entra group's Members tab in the cloud pane, and in the
**Distribution group members** window for an Exchange group.

*(2.3.2.)* Membership changes are handed to the directory rather than worked out here first, which
makes them safe to repeat: adding somebody who is already a member, or removing somebody who is not
one, succeeds quietly instead of reporting an error. Re-running a scenario that partly applied is
therefore fine. It also fixes a silent failure — the old check compared distinguished names
letter-for-letter while AD ignores case, so a name that arrived in a different casing (from a CSV,
from Entra, from an older export) made a removal skip and still report success. And one duplicate no
longer costs the rest of a batch: if the directory refuses the group as a whole, each member is
retried on its own, and anything that does fail is named along with how many succeeded.

### Exporting members to CSV

*(2.3.3.)* Select one group or several in the object list, right-click, and choose **Export members to
CSV…**. One row per member, with the group repeated on each row so several groups can share a file and
still be told apart — sort or filter by **Group** to separate them again.

Columns: `Group`, `Group DN`, `Member`, `Member DN`, `Status`.

**Append members to CSV…** adds to a file you already have instead of replacing it. It asks for an
existing file, checks that the file really is one of these exports, and refuses if it is not — appending
these columns to an unrelated spreadsheet would leave a file that reads as neither. It also fixes up a
missing line break at the end of the old file, which would otherwise join the first new row onto the last
old one.

> **Read the Status column.** It is blank for an ordinary member. It is not blank when the export could not
> tell you everything:
>
> - **INCOMPLETE** — the member list was cut short, and the group has more members than the file shows.
>   Every row of that group carries this, because sorting the sheet would otherwise separate a single
>   warning from the group it belongs to.
> - **UNREADABLE** — the group **has** members, but they are not readable with your permissions. Rare, and
>   it means what it says.
> - **No members** — confirmed empty.
>
> Active Directory reports an empty group and an unreadable one identically: in both cases it simply omits
> the member attribute. The app settles which it is by looking the other way down the link — `memberOf` is
> kept on each member object, under that object own permissions rather than the group ones, so a group
> whose members are hidden still has members pointing back at it.
>
> A group that produced no rows still gets one, saying which of those applies. Dropping it would leave you
> unable to tell an empty group from one that was silently skipped.

### Paste a list of members

*(New in 2.3.0.)* **Paste a list…** sits beside *Add members…* on an AD group, an Entra group and a
distribution group. Paste up to **100 entries**, press **Resolve**, and review what every line
resolved to before anything is written.

**What it accepts.** One person per line, mixed freely: email addresses, logon names, `Doe, Jane`,
plain display names, `Jane Doe <jane@contoso.com>`, bulleted (`- `, `• `, `* `) or numbered (`1. `,
`1) `) lines, quoted spreadsheet cells, tab-separated columns, and a whole Outlook **To:** or **Cc:**
line carrying several recipients. A semicolon always separates people; a comma only separates when
the line holds more than one `@` and every piece has one, so `Doe, Jane` stays one person. Blank
lines are skipped. A `Doe, Jane` entry is searched as "Jane Doe", because that is the order the
directory stores it in.

**A line resolves itself only when an exact match returns exactly one person.** Both halves matter:

- A **near match** never resolves a row even when it is the only hit — it shows as *Close match —
  confirm*, for you to settle from the drop-down. A search hit is a guess about a half-specified
  name.
- An exact match that returns **two or more** people shows as *{n} matches — choose*. Two people
  really do share a display name, and picking the first is how the wrong one gets added.

There is no recycle bin for group membership, and the audit trail records the add as a deliberate act
by whoever ran it.

Rows reading **Not found**, **Already a member**, **This is the group itself**, **Same person as
line *n***, or still awaiting a choice are **skipped**. Lines that could not be read, repeated lines,
and anything past the 100-entry limit are **counted in the status line** rather than dropped
silently — a discarded line looks exactly like a line that found nobody, and you would go hunting for
a person who was never searched for.

Each candidate is labelled with the display name and the address or logon name behind it, and a
non-person candidate carries its recipient kind in brackets — a group in a list of people is nearly
always a mistake, and a nested one is invisible afterwards.

**Names are resolved against the directory that owns the group's membership**, never against
whichever one the pasted text happens to look like. A cloud-only user has no distinguished name for
an on-prem group, and a user with no mailbox cannot join a distribution list. That has three
practical consequences:

- **On-prem AD** resolves users only — the filter is `(&(objectCategory=person)(objectClass=user)…)`,
  so pasting the name of a group or a contact returns *Not found*. It also runs one unbounded exact
  search per term, plus a second unbounded `anr` search for every term the first one missed, so paste
  identifiers (UPN, logon name, address) rather than partial names against a large domain.
- **Entra ID** searches the users collection only, and compares whole strings, so a bare logon name
  like `jdoe` lands in *Close match — confirm* rather than resolving itself. On the AD and Exchange
  paths the same text matches exactly and resolves.
- **Exchange Online** returns any recipient type, so distribution groups, mail contacts and shared
  mailboxes can all appear as candidates. Read the bracketed kind before you confirm.

Editing the paste box after resolving clears the grid and asks you to press **Resolve** again, so the
previous list can never be written by accident. Pressing **Add these members** with nothing settled
does not close the window. **The dialog itself never writes** — it hands the list back to the
membership editor that opened it, which runs its own confirmation listing every person by name. The
last thing you see before the write is who is being added, not how many.

**Add only, one group at a time.** Removing several members at once already works in the editors, and
removal is the more destructive direction — it deserves its own confirmation design rather than
inheriting this one.

### Open a member from the list

*(New in 2.3.0.)* Double-click a member on a group's **Members** tab — on-prem or cloud — to open
**that member in its own non-modal properties window**. The group you were working on stays where it
was, and several members can be open at once. Only a row counts: a double-click on a column header or
on empty space below the last row does nothing. It is not wired to the **Member Of** tab.

## Add selected users to groups

Select one or more objects in the list and use **Action ▸ Add to Groups…** (or the toolbar
button) to pick multiple groups and add every selected object to all of them in one confirmed batch,
with a per-object result report.

The picker searches on-prem AD, Entra ID and Exchange Online distribution groups and lets you add any
mix of them into one basket; each row is labelled with the service it came from, and each membership
is written through that service.

## Copy groups to user

**Action ▸ Copy Groups to User…** copies one user's memberships onto another. Untick any you don't want,
pick the target with **Pick user…**, then **Copy**. The target's existing memberships are left as-is;
this only adds. Each row is labelled with the backend that owns it — *Exchange* rather than *Cloud*
for a distribution list — before you apply anything, and each membership is written through that
backend.

## Bulk edit

Multi-select rows in the list (including advanced-search results) and run **Bulk Edit** to set
attributes, enable/disable accounts, or add and remove group membership across every selected object.
Every object's outcome is reported individually and one failure never aborts the batch.

*(2.3.11.)* The confirmation has a **Save a log of these changes** checkbox. The log records, for each object,
what every change replaced and whether it went in. See [A log of the changes](#a-log-of-the-changes).

## New-user templates

Create / save / recall / edit / delete templates (**User Templates…** button, **Tools ▸ User
Templates…**, or from the New User wizard). A template stores a target OU, a UPN suffix, the logon-name,
display-name, email, UPN and proxy-address patterns, the default details a new user gets (the same fields
as New User and Copy User: job title, department, company, office, telephone, description, street, city,
state, ZIP and country, plus **Other attributes** for anything else), a default manager, and groups to add.
The country is picked by friendly name and stored as `co`, `c` and `countryCode` together. Every value
can use **tokens**:
`{first} {last} {middle} {firstInitial} {lastInitial} {middleInitial} {initials} {sam} {upnSuffix}`
(e.g. `sAMAccountName = {firstInitial}{last}`, `userPrincipalName = {sam}@{upnSuffix}`).

The template's groups come from the unified picker, so one template can carry on-prem AD groups,
**Cloud (Entra ID) groups** and **Exchange distribution groups** together; the New User wizard shows
them in those three labelled buckets, each row individually tickable.

The **New User** wizard takes first/middle/last/initials and an optional **Employee ID**
(`employeeID`), can **generate a passphrase** (three
Title-cased words joined by a random `-` or `_`, then one more separator and five random unambiguous
characters — e.g. `Brave-Tiger_Maple-7kR2m`; readable, yet the casing, the symbol and the suffix cover
AD's complexity rule between them. The same generator serves New User, Copy User, Bulk Create and
Reset Password), and previews the resolved attributes
live before creating the account. It can also run an **Entra Connect delta sync** after creating and
issue a **Temporary Access Pass** (lifetime 10–43200 minutes, optionally one-time use) once the user
has synced. Both the template editor and the New User wizard are non-modal windows.

If the password cannot be set on the channel in use, the user is still created — **disabled** — and
the result says so.

### Which template a window opens on

*(2.3.5.)* The template editor has an **Open new users on** picker under the template list. Whatever
you choose there is where **New User**, **Bulk Create Users** and **Copy user**'s naming picker land
when they open. It saves as you choose it — there is no Save button for one dropdown.

**“(No template — start from scratch)” can be the default**, for anyone whose work is mostly one-offs.

Three things worth knowing:

- **It says where a window OPENS, not what it keeps.** Choosing something else in New User stays
  chosen; the default is not re-imposed when the window reloads its template list.
- **Bulk Create always needs a template.** Every batch row builds from one, so when the default is
  “no template” Bulk Create uses the first template by name instead. It declines the setting rather
  than selecting nothing and leaving the rows pointing at a template no longer shown.
- **A deleted or renamed default falls back** to the first template by name, and the windows still
  open. The setting is left alone rather than rewritten, so renaming a template and renaming it back
  does not lose your default in between.

Until you set one, every window behaves as it always did: New User and Bulk Create open on the first
template by name, and Copy user on **Standard User** — which used to be hardcoded and is now just the
fallback when no default is set.
### The same fields in every user form

*(2.3.10.)* New User, Copy User, a Bulk Create row and the template editor all show the same details:
job title, department, company, office, telephone, description, street, city, state, ZIP and country,
and **Add attribute…** for anything else in the attribute catalogue. It is one shared set of fields, so
they can't drift apart again.

In **New User** the details are shown whichever template is chosen, filled in from the template, and
editable. They used to be hidden once a template was picked, so a title or description that differed
from the template could not be set. The form owns what it shows: clear a field the template filled and
it stays empty, rather than the template's value coming back unseen. Switching template replaces only
what you haven't typed over. There is also a **Display name** box, which follows the template's
pattern until you edit it.

The **Other attributes** picker now works: its value pointed at a property the attribute list doesn't
have, so picking an attribute there could not set it.

A template's **default manager** is kept by GUID as well as DN, like its groups, so renaming or moving
the manager, here or in ADUC, no longer breaks the template.

### Logon names are at most 20 characters

*(2.3.10.)* A user's pre-Windows 2000 logon name (`sAMAccountName`) can be at most 20 characters, and AD
refuses a longer one only when the account is written. New User, Copy User and Bulk Create now refuse it
first. New User and Copy User say so under the logon-name box as soon as the name would be too long, for
example "christopher.vanderberg", which `{first}.{last}` makes of an ordinary name (22 characters). Type a
shorter one in **Logon name override** (New User) or **Logon name** (Copy User). Bulk Create names the row; edit
it, or give the CSV a shorter **Logon name (sAMAccountName)**. The name is refused rather than shortened,
because the logon name also feeds the email address and UPN patterns.

### Building a user without a template

*(2.3.5.)* **No template — start from scratch** is the first entry in the template dropdown. The
details are empty then, and anything left blank is simply not written.

New User used to *require* a template, and the reason was narrower than it looked: everything that
makes the account — the common name, the logon name, the display name, the UPN — was already being
derived from the names you type. The template only supplied defaults on top. A one-off account, a
contractor, a service account that fits no template: all of them had to borrow one.

Rules worth knowing:

- **What you type wins.** Typed values are applied after the template's defaults, the same rule mail
  and UPN already followed. With no template there is nothing to lose a fight with.
- **The logon name stays derived.** `sAMAccountName` is not offered as an ad-hoc attribute. It is
  computed from the names, and setting it by hand here would let the logon name disagree with the
  common name and UPN computed from the same names.
- **Nothing is saved.** The from-scratch entry is a choice, not a template, so it cannot be saved,
  exported or picked up by the template store by accident. Switching to it clears what the *template*
  supplied and leaves everything you typed alone. It can still be made the **default** — see above.

Templates are JSON files in `%APPDATA%\UnifiedDirectoryManager\Templates`. The template editor's
**New**, **Clone**, **Delete**, **Import…** and **Export…** buttons manage the set; Export writes one
template out as a `.json` file for someone else to Import.

### Target OU picker

The New User wizard, the template editor and the New Group dialog all have a **Browse…** button that
opens a directory-tree picker, so you choose the target OU/container instead of typing its DN.

Advanced search's **pick OUs** uses the same tree with tick-boxes. *(Fixed in 2.3.2: it opened with
nothing ticked and returned nothing, so the search scope you already had was discarded. It now opens
with your current OUs ticked and keeps them — including ones further down the tree than you have
expanded, and ones the directory no longer has, which are handed back untouched rather than dropped.)*

### Where the password and access pass end up

*(2.3.5.)* After a create, the **password** and the **Temporary Access Pass** appear in a highlighted
panel directly above the progress pane, each with its own **Copy** button.

They were already on the form — the password beside the Generate button, the pass under the TAP
settings — but both sat in the left-hand scrollable column. With your eyes on the progress log, the
two values that have to be captured before the window closes were off screen unless you knew to
scroll for them. The panel is an *additional* copy; both stay where they were produced.

The panel appears only when there is something in it, and disappears with the form when you reset it.

*(2.3.5.)* The **Progress** pane now spans the full width of the New User window rather than sharing
a narrow column with the form. Copy user already did.

### Keeping a record of a creation

*(2.3.3.)* The **Progress** pane on **New User** and **Copy user…** has **Copy log** and **Save log…**
beside it. Both produce the same text: a header naming what was done, to which account, by which
directory account and when, then every progress line exactly as it appeared, then the closing outcome.

**Save log…** defaults to the same folder scenario logs and deleted-group records go to (**Settings ▸
Logs**), named `new-user-<name>-<date>.log` or `copy-user-<name>-<date>.log`, so one ticket's paperwork
ends up together. Cancelling the save changes nothing.

*(2.3.3.)* The record also lists **every attribute the account was created with**, one per line, under
a heading that counts them:

```
✓ Created CN=Jane Doe,OU=Sales,DC=contoso,DC=net
• Attributes set (7):
    company                 Contoso
    department              Sales
    displayName             Jane Doe
    mail                    jane.doe@contoso.net
    proxyAddresses          SMTP:jane.doe@contoso.net
    sAMAccountName          jdoe
    userPrincipalName       jane.doe@contoso.net
```

They are listed by their **LDAP names** (`sAMAccountName`, not “Logon name”), because the record gets
filed against a ticket and whoever picks it up needs the name they can act on. Sorted alphabetically,
so two records of the same account can be compared line by line. Proxy addresses appear in the list
even though they are set separately, matching what the preview showed you before you pressed Create.

The attributes are recorded **after** the account is created, not before: until it succeeds they are a
proposal rather than a record of anything.

**Copy log** exists because each progress line is its own read-only box — you can select one line, but a
drag will not cross lines, so there is no way to select the whole pane by hand.

> The record deliberately contains **no password and no Temporary Access Pass**. The password step says
> only that it was set, and the TAP step only that one was issued; neither value is written. A test
> enforces that, because this text now goes to a file on disk.
>
> *(2.3.3.)* That holds for the attribute list too. An attribute whose name contains *password*,
> *pwd*, *secret* or *credential* is listed by name with its value shown as `(not recorded)` — so the
> record still shows that something was set, without saying what. No attribute the app sets today goes
> anywhere near those words; the check exists so that one added later cannot quietly start writing a
> credential to disk.

## Copy user

**Action ▸ Copy User…** (or **Copy user…** on the row right-click) creates a new user from an existing
one. Naming autofills from the chosen naming-convention template, including its **proxy addresses**
*(2.3.10.; Copy User used to write none)*. Title, department, company, office, address, country, manager
and group memberships are copied from the source, with the groups editable on the right. **Telephone and
description start empty**: like the employee ID, they belong to the person. The details are the same
fields as New User's, with **Add attribute…** for anything else. It offers the same delta sync and
Temporary Access Pass steps as the New User wizard.

**Employee ID is deliberately not copied.** It identifies a person, so carrying it over would give two
people the same one. The field is on the copy form, blank, ready for the new user's own value.

**Save as template…** leaves it out for the same reason — it is not offered as a capturable row at
all. A template applies to everyone created from it, and its attribute rows are ticked by default, so
an employee ID captured from the source user would have been handed silently to every future hire
made from that template.

## Bulk create users

**Action ▸ New ▸ Bulk Create Users…** (or the **Bulk Create Users…** toolbar button) provisions many users in one
pass. Pick a batch **template** (it supplies the defaults — target OU, UPN suffix, attribute/token
defaults, on-prem and cloud groups), then build the batch list two ways:

- **Add user…** opens the **standard New User form** (in capture mode) so you configure each user
  with the same fields you'd use to create one — per-user OU, manager, proxies, on-prem + cloud
  groups, and a per-user Temporary Access Pass. Clicking **Add to batch** validates and adds them to
  the list rather than creating the account immediately (the password and Entra-sync sections are
  hidden — the batch handles both). Everything typed here goes into the row, details included
  *(2.3.10.; a job title or department typed here used to be dropped)*. Reopening a row shows its
  values in the form: its CSV columns in the matching detail fields over the template's, and any other
  attribute as an **Other attributes** row, so saving it back keeps exactly what you see.
- **Import CSV…** adds rows in bulk (columns below). **Download CSV template** writes a starter file
  with the right headers, now including Company, Office, Telephone number and Description.

The list is read-only; **double-click a row or click Edit** to reopen it in the New User form, **✕**
to remove one, or **Clear all** to empty the batch. Cloud (Entra) groups and a Temporary Access Pass
are **per user**. Press **Create users** to run it.

The run is **phased** so it scales (unlike the single-user wizard's per-user sync wait):

1. create **every** user on-prem (a single failure never aborts the batch);
2. if any row needs cloud (groups / a TAP), run **one** Entra Connect delta sync for the whole batch;
3. wait for the new users to appear in Entra ID (one settle, then a shared poll);
4. add each row's cloud groups and issue its Temporary Access Pass.

**Passwords:** each user gets a unique, human-readable **passphrase** — three Title-cased words joined
by a random `-` or `_`, then five random characters (`Brave-Tiger_Maple-7kR2m`). Users are **not**
forced to change it at next logon unless you tick
**Require password change at next logon**, and the pre-run confirmation states which it is. Passphrases
(and any TAPs) are shown **once** in the **post-run report** — copy them, or **Export CSV…** (the
export contains the plaintext passwords, so it warns you and you store it securely). Passphrases and
TAPs are **never written to the log**. If the post-create sync fails, the on-prem accounts still
exist and a **Retry cloud** button re-runs the sync/groups/TAP without recreating anyone.

**CSV columns** (header names, case-insensitive; unrecognized headers map to attributes by friendly
name or by raw `lDAPDisplayName`, e.g. `Employee ID`, `Department`, `Office`, `Title`):
`First name`, `Middle name`, `Last name`, `Initials`,
`Logon name (sAMAccountName)`, `User logon name (UPN)`, `Email`, `Manager` (sAMAccountName / UPN / DN,
resolved best-effort), `Cloud groups` (`;`-separated names, resolved best-effort), `Issue TAP`
(yes/true). Anything that can't be mapped or resolved is reported as an import warning rather than
dropped.

### When a post-sync step fails

*(New in 2.3.0.)* Appearing in Entra ID is not the same as being usable: Graph, Exchange and the
tenant's write limiter all catch up at different speeds. The three post-sync cloud steps — **Entra
group adds**, **Exchange distribution group adds** and the **Temporary Access Pass** — therefore
retry automatically when the failure means "the directory hasn't caught up yet". The progress log
says so while it waits: `… <group>: the directory hasn't caught up yet — retrying in 10s (1 of 10)`.
This applies to New User, Copy User and Bulk Create alike.

*(2.3.5: ten attempts, ten seconds apart — up from four attempts eight seconds apart — and both
numbers are now yours to set. See **How long it keeps asking**, below.)*

**Only five wordings are retried**, all of them Microsoft's for "not visible to the service yet" or
"too many concurrent writes": *queried reference-property objects are not present*, *Couldn't find
object*, *couldn't be found*, *concurrent requests*, and *Please wait briefly and retry*.

**Nothing else is retried.** A permissions or RBAC failure, a missing consent, a bad identity, a
licensing failure or a policy rejection fails on the first attempt and is reported immediately — a
broad retry turns a real, permanent failure into a long wait ending in the same error. So **if a step
failed instantly, treat it as a real failure and check the account's roles**; re-running it without
fixing the permission will fail the same way.

If a step still fails after the retries, the error you see is the real one. The account already
exists, so do not recreate it: run **Tools ▸ Entra Connect Delta Sync…**, then add the remaining
groups from the user's **Cloud** tab (**Member Of ▸ Add to groups…**). A **Temporary Access Pass
cannot be issued from there** — the app only issues one as a step of New User, Copy User or Bulk
Create, so a pass that was missed has to come from the Entra admin center.

Every line of a progress log — New User, Bulk create, Copy user, Copy groups and the scenario runner
— can be **selected with the mouse and copied with right-click ▸ Copy** *(New in 2.3.0.)*, and the
scenario progress window additionally has a **Copy log** button that puts the whole log on the
clipboard at once. Attach that text to a ticket rather than a screenshot.

### How long it keeps asking

*(2.3.5.)* **Settings ▸ Retries** sets how many attempts each service gets and how long the app waits
between them. Entra ID and Exchange Online are set **separately**, and the defaults differ from each
other's history for a reason: a Graph failure comes back in well under a second, so an attempt costs
little more than the wait, while an Exchange call that *hangs* rather than answering costs the full
90-second Exchange budget before the wait even starts. One number governing both would be too
impatient for Exchange or needlessly slow for Entra.

Both start at **10 attempts, 10 seconds apart**. The allowed range is **5–50 attempts, 5–60 seconds
apart**.

The page shows what the numbers cost **as you type them**, because "50 attempts, 60 seconds apart"
is not something anyone can decide about:

```
Entra ID (cloud groups, Temporary Access Pass)
  Attempts [ 10 ]   waiting [ 10 ] seconds between them
  → Up to 1 min 30 s of waiting per group. A Graph failure returns almost at once, so this is nearly all of it.

Exchange Online (distribution groups)
  Attempts [ 10 ]   waiting [ 10 ] seconds between them
  → Up to 1 min 30 s of waiting per group, or 16 min 30 s if Exchange stops answering.
```

The gap is capped at a minute rather than the five you might expect. At 50 attempts a five-minute gap
is over four hours of waiting on a single group, which is not a setting so much as a way to lose an
afternoon; a minute keeps the worst case under an hour and still rides out the lag this exists for.

A number outside the range is **clamped, not rejected**. These live in a settings file that a newer
build or a text editor may have put anything into, and refusing to provision a user over a bad number
would be the worse failure. Zero means "never set" and clamps *up*, so an old settings file does not
silently switch retries off.

Changes apply to **the very next creation** — the settings are re-read per operation, so you do not
have to restart the app or close the New User window.

### Cancel cloud steps

*(2.3.5.)* **New User** and **Copy user…** have a **Cancel cloud steps** button beside the progress
pane, enabled only while the cloud work is running. Without it, a longer retry would be a trap rather
than a setting: the only way out of a 50-attempt wait would be killing the app.

Cancel interrupts the **wait** as well as the attempts. A cancel that only took effect between
attempts would leave you watching a full gap finish first, which does not read as cancelling.

**The account is not undone.** Cancelling reports what actually happened — the user exists, and any
groups added before the stop are still added — because a flat "cancelled" would send you looking for
an account that is already there. Finish the remaining groups from the user's **Cloud** tab
(**Member Of ▸ Add to groups…**) rather than recreating the user.

## The cloud sign-in is checked at startup

*(2.3.4.)* When the app opens it quietly checks whether the saved Entra ID sign-in still works, and
shows a warning bar if it does not — the same yellow bar used when on-prem AD is not connected, with a
**Sign in…** button that opens **Settings ▸ Cloud**. You can also sign in deliberately from
**Tools ▸ Sign in to Entra ID…**.

It checks by **actually asking for a token**, not by looking at whether a sign-in was once saved. The
saved sign-in outlives the token it was saved with: it stays on disk after the refresh token ages out
(roughly 90 days idle), after consent is withdrawn, and after the account is disabled. Looking only at
what was saved would report “signed in” for an account that stopped working months ago, and you would
find out at the first cloud operation of the day instead.

**It will never open a sign-in window by itself.** The check uses a credential that cannot prompt, so
opening the app to look up an on-prem user does not put a browser in front of you.

Three things it deliberately does not do:

- **Nothing at all if Entra ID was never set up here.** No tenant, no warning. A machine used only for
  on-prem work has not got a problem.
- **It does not say “signed out” when it could not tell.** If the network is down, the bar says the
  check could not be completed and quotes why — and offers **no** Sign in button, because signing in
  cannot fix a network that is down.
- **It does not block startup.** The check runs after the on-prem connection attempt, in the
  background, and a failure in the check itself never stops the app opening.

## Deleted objects (AD Recycle Bin)

*(2.3.4.)* **Tools ▸ Deleted Objects…** lists what has been deleted from the domain and is still
recoverable — what it was called, what type it was, which container it was deleted from, and when.
Filter by name, logon name or old location. It is **read-only**: nothing here can be restored yet.

The line above the list tells you which of three situations you are in, because all three produce an
empty grid and they mean entirely different things:

- **The Recycle Bin is enabled** — the list shows what can still be brought back, and for how long.
- **It is not enabled** — you are looking at *tombstones*. AD strips almost every attribute when it
  makes one, so you can see that something was deleted and roughly what it was, but it cannot be
  restored with its group memberships. The window says so rather than pretending otherwise.
- **You cannot read it** — reading the Deleted Objects container is a **Domain Admin** right by
  default. If your account has not been granted it, the window says that instead of showing an empty
  list, which would read as “nothing has been deleted”.
- **The domain controller refused the request** — reading deleted objects needs an LDAP control, and
  the app asks for it in a way the DC must either honour or reject. A DC that quietly ignored it would
  answer with an empty list, so being told is better than being misinformed.

**Include recycled** also lists objects past the recoverable window. They are off by default: those
cannot be brought back, and a list mixing them in invites trying.

> Names look right here even though AD does not store them that way. A deleted object's `cn` is
> rewritten to `Jane Doe\0ADEL:<guid>` so that two objects deleted from different places cannot
> collide in one flat container; the window shows the name the object actually had.

## Scenarios

A scenario is a named, reusable sequence of actions run in order against one or many selected
objects — a Terminate-User flow, for example. Build them in **Tools ▸ Manage Scenarios…** and run one
from **Tools ▸ Run Scenario on Selected** or the list's right-click **Run scenario** submenu.

Available steps:

- **On-prem:** disable, enable, unlock, add to groups, remove from groups, remove from **all** groups,
  set an attribute, clear an attribute, set the description, move to an OU. Values support the
  `{date} {datetime} {time} {admin} {name}` tokens.
- **Entra ID:** disable the cloud account, enable it, revoke sign-in sessions, add to cloud groups,
  remove from cloud groups, remove from **all** cloud groups (dynamic and on-prem-synced groups are
  skipped, because their membership is not managed there).
- **Exchange Online:** convert the mailbox to shared, convert it back to regular, set internal
  forwarding, clear forwarding, and **delegate the mailbox to the user's manager** (Full Access,
  auto-mapped).
- **Save an operation log** — a meta-step that makes no directory change. It writes a plain-text
  record of every step taken and every change made, including the DNs and ids of groups that were
  removed, so the memberships can be re-added.

Before a run, the confirmation lists every step in order and calls out the consequences that are not
obvious from the step list: that removing all groups is **not** recorded unless a save-operation-log
step is present; that moving a directory-synced object can make the next Entra Connect sync disable or
soft-delete the cloud user and mailbox (recoverable for about 30 days); and that cloud and Exchange
steps need an Entra sign-in, and an Exchange admin role, and act on each object's synced twin or
mailbox — skipped per object where no match is found.

Scenarios are JSON files in `%APPDATA%\UnifiedDirectoryManager\Scenarios`.

## Entra Connect delta sync

**Tools ▸ Entra Connect Delta Sync…** runs `Start-ADSyncSyncCycle -PolicyType Delta` on your Entra
Connect (Azure AD Connect) server via PowerShell remoting (WinRM). Enter the server (remembered for
next time) and either use your current logged-in user or supply credentials; the account can also be
saved once under **Settings ▸ Entra Connect** and reused everywhere a sync runs. Output is shown in
the dialog.

WinRM must be enabled on the Connect server and the account must be allowed to run the ADSync cmdlet.
From an Entra-only client the "current user" option typically won't authenticate, so supply on-prem
credentials.

*(2.3.2.)* The sync gives up after five minutes and stops the helper process it started. It used to
wait forever, so an unresponsive Connect server stalled New User, Copy User and Bulk Create until the
app was killed; Bulk Create's own Cancel can now reach it too. Either way the report says the sync
**may already have started on the server** rather than calling it a failure — the command only asks
for a cycle to be queued, so a sync can well be running by the time the app stops waiting. Check
Entra Connect before starting another one.

## Entra ID (cloud)

*(2.3.3.)* **Right-click a row** in any cloud list for its actions: **Properties…**, and on the Users list
**Enable**, **Disable** and **Revoke sessions**. The menu acts on the row you right-clicked, or
on every ticked row when you have ticked some — the same rule the on-prem list follows.

The buttons above the list are unchanged and still act strictly on the **ticked** rows, which is what the
count beside them refers to.

Signing in adds an **Entra ID (cloud)** root to the tree with **Users**, **Groups** and **Devices**.
Each list searches server-side from the **Search** box, filters client-side from **Show:** and
**Filter:**, and pages with **Load more**.

- **Users** filter by Enabled, Disabled, Synced from on-prem, Cloud-only. Tick rows to **Enable**,
  **Disable** or **Revoke sessions** in bulk.
- **Groups** filter by Security, Distribution, Microsoft 365, Teams, Synced from on-prem, Cloud-only.
- **Devices** filter by Compliant, Non-compliant, Hybrid joined, Entra joined, Enabled.

Selecting a row fills the detail pane. Its property sections are:

- **User** — Identity, Account, On-premises sync, Organization, Contact. Plus **Licenses**
  (*Assign license…* / *Remove selected*) and **Member Of** (*Add to groups…* / *Remove selected*),
  and **Disable** / **Enable** / **Revoke sessions** in the header.
- **Group** — Identity, Type, Mail, On-premises, Dates, plus a **Members** tab.
- **Device** — Identity, Operating system, Join / management, State, Hardware. Every device row is
  read-only; there is nothing cloud-editable on a device in this SDK.

**What you can edit here.** On a **cloud-only** user: display name, first and last name, job title,
department, company, employee ID and type, office, street, city, state, postal code, country, mobile
and fax. On a **cloud-only** group: display name, description and mail nickname. A distribution list
or mail-enabled security group is the exception *(2.3.10.)*: Graph cannot change those, so in this list
their rows are read-only and point you to **Rename…** or to the group under Exchange Online. **Usage location**
is editable even on a synced user, because a licence cannot be assigned until it is set. Everything
else is read-only, and says which of the two reasons applies: *Synced from on-premises AD — edit it
in Active Directory and run a directory sync*, or *System-managed — not editable in Entra ID*.
Unknown properties are read-only by default rather than optimistically writable.

Edits collect in a **Save changes / Revert** bar at the bottom of the pane.

**Removing a licence is guarded.** Taking an Exchange-providing licence off a user who still has a
**regular** mailbox deletes that mailbox after about 30 days. Where the app can determine that is the
case, the confirmation says so prominently and suggests converting the mailbox to shared first.

## Exchange Online

*(New in 2.3.0.)* Exchange Online has its own root in the tree, with **Mailboxes** and **Distribution
groups**. It appears whenever you are signed in to Entra ID — even if Exchange itself is not
configured, or PowerShell 7 or the module is missing — because those failures are only discoverable
on first use, and a missing section is indistinguishable from a bug. The list pane explains what to
fix instead.

Both lists search **server-side** on display name, primary SMTP address and alias. Wildcards you type
are stripped: the app supplies its own leading and trailing wildcard, and a `*` in the middle of a
term is rejected by these cmdlets.

**Both lists are capped at 200 rows, not paged.** Exchange PowerShell has no continuation token, so
there is no "Load more" to offer. A truncated list says so in the status bar —
`… capped at 200; narrow the search to see the rest` — rather than passing itself off as the whole
set. **Export all…** runs under a higher cap of 5000 and appends its own sentence when it truncates.
Exchange exports are named with an `exchange-` prefix.

Microsoft 365 (unified) groups do **not** appear in the Distribution groups list. They are
Graph-managed and live in the Entra **Groups** list.

### Mailboxes

Default columns are display name, **Primary SMTP**, **Mailbox type**, **User principal name** and
**Directory sync**; alias, hidden-from-address-lists, created date and object ID are available from
**Columns ▾**. **Show:** filters by User mailboxes, Shared mailboxes, Rooms and equipment, Synced
from on-prem, Cloud-only.

Selecting a mailbox loads eight property sections, each its own tab: **Identity**, **Type and
visibility**, **Addresses** (primary, secondary and other, split by the address prefix Exchange
stores), **Delivery and forwarding**, **Quotas**, **Hold and retention**, **Archive**, and
**Protocols** (Outlook on the web, ActiveSync, MAPI, EWS, IMAP, POP).

Two details in that pane are worth knowing:

- **Archive presence comes from the archive GUID, not the reported archive status.** Both are shown,
  but only the GUID-derived answer is labelled as the answer; the other reads *Archive status
  (reported)*. Microsoft documents the status reading `None` for a live archive after a re-license or
  a migration.
- **The Protocols section fails as a unit.** It comes from a second cmdlet behind a second
  permission, so if that read fails the whole section collapses to one row saying it could not be
  read. Rendering the six flags as "—" would use this pane's symbol for "no value" to mean "we
  couldn't read it", and you would conclude ActiveSync was off.

Every mailbox property row is read-only here — *Mailbox settings are changed through their own
actions, not by editing this list*.

**Load size and usage** is a separate button in the pane header, beside the mailbox name. It adds a
ninth section — mailbox size, item count, recoverable items size and count, and last logon. It is not
part of the normal load, and it is never run across a list, because it queries the **mailbox store**
rather than the directory, takes **one mailbox per call**, and fanning it out is the documented way to
exhaust the Exchange throttling budget and trigger *Micro Delay Applied*. The button switches off once
the figures are on screen, so it cannot invite a second expensive read.

### Mailbox actions

The **Actions** tab on a mailbox — the same control as the **ExOL** tab on the AD edit pane, on the
same view model, so the two cannot drift apart — offers:

- **Look up mailbox**, which fetches the mailbox and its delegates. It is a button rather than an
  automatic fetch because the first Exchange connect of a session is slow.
- **Convert to Shared** / **Convert to Regular**, so a departing user's mailbox survives unlicensing.
  Convert is hidden for room and equipment mailboxes.
- **Set forwarding…** / **Clear forwarding** for internal forwarding, with an optional *Also deliver
  a copy to the mailbox*.
- **Delegates** — grant, change or remove **Full Access**, **Send As** and **Send on Behalf**, with an
  **Auto-map (Full Access)** option. Each permission is applied independently and idempotently:
  "already exists" counts as success on an add, "not present" as success on a remove, and one failing
  does not skip the others.

Every action confirms first, and the pane **re-reads the mailbox afterwards**, copying the new values
back into the list row so the *Mailbox type* column agrees with what you just did. Two things follow
from that re-read and are normal: the tab strip returns to the first properties tab (one click back to
Actions), and any size-and-usage figures you had loaded are cleared, so press **Load size and usage**
again if you still need them.

The **ExOL** tab on the AD edit pane remains the route to these actions for a **hybrid user who has no
row in the Exchange list at all**.

### Distribution groups

Default columns are display name, **Primary SMTP**, **Type**, **Directory sync**, **Managed by** and
**External senders**; join restriction, alias, hidden-from-address-lists, created date and object ID
are available from **Columns ▾**. **Show:** filters by Distribution, Mail-enabled security,
**Cloud-only (editable here)**, Synced from on-prem, and External senders allowed. That third filter
is the one that answers "which of these can I actually change from here?".

External senders reads **Allowed** or **Blocked**, which is the inverse of the flag Exchange actually
stores — the app phrases it the way an operator thinks about it, not the way the service stores it.

Selecting a group loads seven sections: **Identity**, **Description**, **Addresses**, **Visibility**,
**Ownership and joining**, **Mail flow**, and **Moderation**. Double-clicking a row, or the
**Members…** button under the group's name in the pane header, opens the **Distribution group
members** window with **Add members…**, **Paste a list…** and **Remove selected**. The **Rename…**
button beside it changes the group's name and, optionally, its primary address *(2.3.10.)*; see
[Groups: create, rename, modify, delete](#groups-create-rename-modify-delete).

Adds and removes run one Exchange call per member — that is what the cmdlets accept — and each is
reported individually. Both are idempotent, and the list re-reads from the server afterwards rather
than being patched locally, because the server is the authority on what actually stuck.

#### What you can change

Thirteen settings are editable. Every one with a fixed set of values is a **drop-down, never a text
box** — typing the value would be a spelling test whose wrong answers are either a silent no-op or a
service error.

| Setting | Choices |
|---|---|
| Description | free text, clearable |
| MailTip | free text, up to 175 characters |
| Room list | Yes only — see below |
| Hidden from address lists | Yes / No |
| Members can join | Open / Closed / ApprovalRequired |
| Members can leave | Open / Closed |
| External senders | Allowed / Blocked |
| BCC blocked | Yes / No |
| Delivery reports go to | Message sender / Group owner |
| Send auto-replies to sender | Yes / No |
| Moderated | Yes / No |
| Notify senders | Always / Internal / Never |
| Secondary addresses | semicolon-separated addresses |

Six **recipient lists** are editable too, each through a picker seeded with what is already there:
**Owners**, **Send on behalf**, **Accept only from**, **Reject from**, **Moderators** and **Bypass
moderation**. Addresses behind the displayed names are resolved only when you open an editor, because
a display name cannot be written back and resolving on open would cost a directory lookup per entry
on every group you click.

**Recipient lists are saved as an add/remove difference, never as a replacement.** That matters
because a role group such as *Organization Management* — which owns most groups — can be **read out
of** a list but never **written back to** it: it is not a mail recipient, and Exchange documents these
properties as requiring a mailbox, mail user or mail-enabled security group. A replacement would
delete such an entry, so entries the app cannot name are **neither added nor removed**. They stay
owners, whatever else you change on that row, and they stay visible in the row's text — dropping them
from the display would make the pane lie about who owns the group.

**Secondary addresses are saved as a difference too**, and only the secondary row is editable. Handing
Exchange a whole address collection with no primary entry in it makes the service promote the first
entry to primary, which is exactly the accident this pane exists to avoid. An added address may not
contain a `:` (a type prefix is precisely how the reply address gets moved), must have exactly one
`@` that is neither the first nor the last character, and must contain no whitespace.

**Delivery reports is one decision, not two.** Exchange stores it as two flags, and Microsoft
documents setting both — or neither — as leaving messages to the group with no return path, which
some mail servers reject. The pane offers one two-value choice and always writes both flags. A group
already in an invalid combination is shown as it really is ("Both the sender and the group owner", or
"Nobody") and the row is made read-only, with a tip naming the state and saying to correct it in the
Exchange admin center. It is never silently normalised.

If a setting's current value is not one of its own choices, the row is downgraded to read-only rather
than offered for editing — the app will not overwrite something it never successfully read.

Saving re-reads the group and copies the new values back into the list row. If the write lands but
the re-read fails, the status line keeps **both** facts, so a read failure cannot erase a write
success or leave the Save bar armed over changes that were already applied.

#### What is deliberately not editable, and why

These are not omissions. Each is a case where the service will not honour the change, or will honour
it in a way you did not ask for.

- **Display name** — a group naming policy rewrites a display name on edit as well as on create, and
  administrators are exempt from it, so the same save behaves differently for everyone else.
- **Primary email address** — changing the address replies come from redirects the group's mail and
  stops the old address working.
- **Alias** — wherever an email address policy applies, which is the usual case for a cloud group,
  changing the alias **also rewrites the primary address**. That is the same consequence as editing
  the primary address, reached by another route. The pane shows an **Email address policy** row
  precisely so you can see whether that applies to this group.
- **Service (routing) addresses** — anything at `*.onmicrosoft.com`. Microsoft 365 maintains these for
  routing; removing one breaks mail flow and the service restores it anyway. They are held out of the
  editable secondary row entirely, rather than offered and then refused.
- **Other (non-SMTP) addresses** — x500 and sip entries, which exist so replies to old messages still
  resolve.
- **Membership hidden** — shown because it cannot be undone: you need to know it is already on.
  Microsoft documents no supported way to turn it back off. It **can** be set when the group is
  created (see below).
- **Room list** — offered in **one direction only**, editable while the group is not a room list and
  closed once it is. Exchange Online has no supported way to turn a room list back into an ordinary
  distribution list, and the repair Microsoft documents is an Active Directory attribute that a
  cloud-only group does not have. A Yes-to-No choice would report success and change nothing. Setting
  it warns you on the row and again in the save confirmation.
- **Max send size / Max receive size** — Microsoft documents these parameters as available only in
  on-premises Exchange. Exchange Online takes the message-size limit from the organization, so they
  can be read but never written.
- **Members can join / leave on a mail-enabled security group** — such a group can only be Closed.
  Exchange rejects Open, and accepts ApprovalRequired without ever sending join requests to an owner.
- **Custom attributes 1–15** — not shown at all. They can silently change what a dynamic rule matches.
- **Converting between distribution and mail-enabled security** — `Set-DistributionGroup` has no
  parameter for it.
- **Deleting a distribution group** — deliberately not in this app. A distribution group is
  **permanently deleted immediately**: there is no 30-day recycle bin, unlike Microsoft 365 and
  security groups. The Exchange admin center already does it.
- **Everything, on a group synced from on-premises AD.** Exchange Online rejects every write against a
  synced group, so the whole pane is read-only and all three of the members window's buttons —
  **Add members…**, **Paste a list…** and **Remove selected** — are replaced by an explanation. In a
  hybrid organisation that is the default case, not an edge case. Make the change in Active Directory
  and let it sync.

One editing refusal remains that is not permanent: a recipient list with **more entries than can be
resolved in one read** cannot be edited here, because the picker would show you only part of it.
Use the Exchange admin center for those.

#### The "?" beside a property row

*(New in 2.3.0.)* Most rows in the cloud detail pane — distribution groups, mailboxes, and Entra
users, groups and devices — carry a small grey **?** circle next to the label. Hover it, or click it
if you would rather; a click works because WPF shows tooltips on hover only, which leaves a touch user
no way to read it at all.

It gives one sentence saying **what the setting is** and, underneath, **the reason it cannot be
changed** when it cannot. One place answers both questions. A row with no "?" simply has no
explanation written for it — an absent explanation is better than a guessed one. The "?" is in the
cloud pane only; the on-premises AD edit pane does not have it.

### Creating cloud groups

*(New in 2.3.0.)* **Action ▸ New ▸ Cloud Group…** in the cloud view, or **New Cloud Group…** on the
right-click menu of the **Entra ID ▸ Groups** or **Exchange Online ▸ Distribution groups** node
(which preselects the matching type). The **Group type** drop-down names its own backend:
*Security (Entra ID)*, *Microsoft 365 (Entra ID)*, *Distribution list (Exchange Online)* and
*Mail-enabled security (Exchange Online)*.

Group management overall is split across three services, and creating, reading membership and
editing properties all go through the one that owns the kind:

| Group kind | Handled by |
|---|---|
| On-prem AD (any scope) | LDAP |
| Entra security | Microsoft Graph |
| Microsoft 365 (unified) | Microsoft Graph |
| Distribution list | Exchange Online |
| Mail-enabled security | Exchange Online |

**The routing is required, not an optimisation.** Graph answers a distribution list's membership with
**403**, and a create of either Exchange-owned kind with **400 — "Cannot Create a mail-enabled
security groups and or distribution list"**.

Name and alias rules **differ by backend**, and the dialog enforces both sets before it calls
anything, because the server-side failures are unhelpful — Exchange in particular does not reject a
bad alias, it silently rewrites it. Switching the type re-validates a name and alias you have already
typed, because a value that was legal a moment ago can stop being legal without you touching it. The
field is labelled **Alias** on the two Exchange kinds and **Mail nickname** on the two Entra ones; one
is required either way — Graph demands it even for a security group that is not mail-enabled — and one
is suggested from the name.

Four checkboxes sit on the dialog because of what they do at create time. **Each appears only for the
kinds it applies to**, so a plain *Security (Entra ID)* group shows none of them:

- **Allow mail from external senders** — the two Exchange kinds. Off by default, matching Exchange,
  where a new distribution group otherwise silently rejects **all** external mail. The dialog always
  sends the value explicitly rather than leaving it to that default. This one *can* be changed later,
  from the group's **Mail flow** section.
- **Send a welcome email to the initial members** — Microsoft 365 only. Off by default, and settable
  **only** as the group is created. Microsoft 365 emails everyone you add unless that is suppressed at
  that moment. An admin building a group from a directory tool is not announcing it, and by the time
  anyone notices, the mail has reached real people.
- **Hide the group in Outlook** — Microsoft 365 only. Off by default, and, like the welcome email,
  settable only while the group is being created.
- **Hide the membership list (permanent)** — every kind except a plain security group, which has no
  membership list to hide. Confirmed before it is applied, because revealing the membership again
  means deleting and recreating the group.

**Owners.** On the Graph path the signed-in admin is seeded as the default owner, because an *admin*
creating a security group with no owners produces an **ownerless group** — Graph auto-assigns the
creator only for Microsoft 365 groups or for non-admin callers. Switching to an Exchange type visibly
drops that seeded row (only the seeded one; an owner you picked is yours), because Exchange addresses
principals by SMTP and puts owners **on** the create, where one unresolvable entry loses the whole
group. There is no ownerless hazard on the Exchange side — Exchange assigns an owner itself. On an
Exchange type the picker also refuses an owner or member with no mail address up front, for the same
reason: one entry Exchange cannot resolve loses the whole create.

After the create, the list reloads with the new group's name pre-seeded as a **server-side search** and
selects it, and the app prefers the **name the service echoed back** over the one you typed, because a
tenant naming policy can rewrite it. If the row still is not listed, the app says so explicitly rather
than leaving you to conclude the create failed.

**Only the list the group landed in is reloaded**, and the two backends are not equally quick to admit
a new group exists. An Exchange group is readable from `Get-DistributionGroup` immediately but takes a
while to reach the **Entra ID** list, because Graph is not immediately consistent and answers with a
**400** during the replication window. A Microsoft 365 group created through Graph takes far longer to
reach the **Exchange Online** list, because its mailbox takes roughly 20–30 minutes to provision.
Reloading the other side would show you an absence that reads as a failed create.

Tenant policy can block a create invisibly and only at write time: group-creation policy for Microsoft
365 groups, the authorization policy for security groups, and naming policy for both. **Global and
User Administrators are exempt from naming policy**, so it will test clean for an admin and fail for
everyone else. The app surfaces the raw policy error rather than reinterpreting it as a permissions
problem.

## Where your data is kept

Everything lives under `%APPDATA%\UnifiedDirectoryManager\` and follows your Windows profile:

- `settings.json` — window size, the edit-pane dock side, tree and pane sizes, the visible columns
  for each list, **favourites** (per domain), the Entra **tenant and client IDs**, the Entra Connect
  server, and the **last successful connection** (domain, the DC actually bound to, fall-backs,
  LDAPS, username — never the password), and *(2.3.5)* the **cloud retry policies** and the **default
  template**. The next launch
  restores your layout and pre-fills the connection dialog with the last DC.
- `Templates\` — new-user templates.
- `Searches\` — saved searches.
- `Scenarios\` — scenarios.
- `Logs\` — the application log.
- `OperationLogs\` — scenario operation logs, logs of saved changes and group-deletion records. Change this folder under
  **Settings ▸ Logs**; leave it blank to use the default.

*(2.3.2.)* `settings.json` is written to a temporary file and renamed into place, so a crash or a full
disk cannot leave it half-written — which used to destroy every pinned favourite. If it cannot be read
at startup it is kept as `settings.bad-1.json` and the app says so, rather than silently starting from
defaults and overwriting it. If you see that message, the old file is still there to read by hand.

Passwords are never stored here. Credentials go to the Windows Credential Manager, and the Entra
sign-in to a DPAPI-encrypted token cache.

## Logging

The app writes a rolling daily log to
`%APPDATA%\UnifiedDirectoryManager\Logs\UnifiedDirectoryManager-YYYYMMDD.log` (Info level: connection
attempts and outcomes, every attribute/group/create/enable-disable/bulk write, warnings and
exceptions; files older than 30 days are pruned). Open it from **Help ▸ View Log File…** (in-app
viewer with Refresh), **Help ▸ Open Logs Folder**, or the **Open Logs Folder** toolbar button. Unhandled errors are written here too.

Passwords, passphrases and Temporary Access Passes are **never** written to it.

## Security notes

- **LDAPS certificate validation is on by default.** If a DC's certificate isn't trusted or doesn't
  match the host/IP you connect to, enable **"Ignore cert errors (insecure)"** in the connection
  dialog — this bypasses MITM protection, so use it only on a trusted network.
- Non-LDAPS connections use Kerberos/NTLM with **signing and sealing** (the channel is
  encrypted/signed).
- Passwords are never written to the log; the log records usernames, servers, DNs and the
  before/after of attribute changes (a local audit trail under your profile).
- Secrets passed to PowerShell — the Entra sync password, the Exchange access token — go via
  **stdin**, never on the command line, and inputs are escaped to prevent script injection.
- CSV export neutralizes spreadsheet formula-injection (`= + - @`) in exported values.
- Dependencies are scanned with `dotnet list package --vulnerable`.

## Build & run

Prerequisites: .NET 10 SDK and the .NET 10 Windows Desktop runtime.

```powershell
dotnet build UnifiedDirectoryManager.sln -c Release        # compile
dotnet run --project src/UnifiedDirectoryManager           # run from source
```

## Publish (self-contained executables)

```powershell
./build/publish.ps1                           # both win-x64 and win-arm64 -> dist/
./build/publish.ps1 -Runtimes win-arm64       # one RID
```

Output: `dist/win-x64/UnifiedDirectoryManager.exe` and `dist/win-arm64/UnifiedDirectoryManager.exe`.
These are self-contained (no .NET install needed on the target) single-file executables for
Windows 10/11.

## Installer (MSI)

For distribution, the app is packaged as a **per-machine MSI** per architecture, built with the
**WiX Toolset v5**. Because the exe is self-contained, the MSI's only payload is
`UnifiedDirectoryManager.exe` — there are **no prerequisites to chain in** (the .NET runtime is
bundled). The installer puts the app in `Program Files\Unified Directory Manager`, adds a Start Menu
shortcut, and registers an Apps-&-Features entry with the app icon and a clean uninstall.

One-time tooling (WiX v5 is the last free version; v6+ require a paid maintenance-fee EULA):

```powershell
dotnet tool install --global wix --version 5.0.2
wix extension add -g WixToolset.UI.wixext/5.0.2
```

Build the installers:

```powershell
./build/build-installer.ps1                    # publishes, then builds both MSIs -> dist/
./build/build-installer.ps1 -SkipPublish       # reuse existing dist/<rid>/UnifiedDirectoryManager.exe
./build/build-installer.ps1 -Runtimes win-arm64
```

Output: `dist/UnifiedDirectoryManager-x64-<version>.msi` and
`dist/UnifiedDirectoryManager-arm64-<version>.msi` — around 60 MB each, since the MSI cabinet compresses
the exe further. The version is read from the csproj `<Version>`. Both share one `UpgradeCode`, so
installing a newer version cleanly replaces an older one. WiX sources live in `build/installer/`
(`Product.wxs`, `notice.rtf`, and `AD.ico` from the project for the Apps & Features entry).

> The Apps & Features icon comes from `AD.ico`, not from the exe. An MSI `Icon` element stores its source
> file **whole**, in the Icon table, so pointing it at a self-contained 70 MB executable embedded the
> application a second time and nearly doubled the installer (133 MB for 70 MB of app). A 3 KB `.ico`
> renders identically.

Deploy interactively (double-click) or silently for GPO / Intune / SCCM:

```powershell
msiexec /i UnifiedDirectoryManager-x64-2.3.0.msi /qn          # silent install
msiexec /x UnifiedDirectoryManager-x64-2.3.0.msi /qn          # silent uninstall
```

## Project layout

```
src/UnifiedDirectoryManager/
  Models/      domain models (AdNode, AdObjectRow, CloudObjectRow, CloudProperty,
               FavoriteEntry, PastedMember, Scenario, SearchQuery, UserTemplate, ...)
  Services/    AttributeCatalog, NameResolver, DirectoryService, GraphService,
               ExchangeService, PastedMemberParser, MemberResolvers, Favorites,
               CloudPropertyHelp, SavedSearchStore, ScenarioRunner, OperationLog
  Native/      CredentialManager (advapi32), DnsSrv (dnsapi)
  ViewModels/  one per screen/dialog (MVVM via CommunityToolkit.Mvvm)
  Views/       windows, the pane controls, dialogs, and DialogService (the
               IDialogService implementation that owns every window)
build/publish.ps1          self-contained publish for both architectures
build/build-installer.ps1  MSI build
build/test-*.ps1           test suites (host script, parser, favourites, dialogs)
```
