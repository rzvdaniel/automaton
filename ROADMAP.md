# Roadmap

Where Automaton is going, in plain words. Each line links to its GitHub issue. This is a direction, not a promise: there are no dates, and the order can change.

## Now

### Open standards and sign-in
- Apps sign people in with their Automaton account through OpenID Connect ([#1715](https://github.com/rzvdaniel/automaton/issues/1715))
- People sign in to Automaton with their company login, two-factor or a passkey ([#1720](https://github.com/rzvdaniel/automaton/issues/1720))
- Admins can offboard a member in one step — disabling access, revoking sessions and keys, and transferring their apps ([#2103](https://github.com/rzvdaniel/automaton/issues/2103))

### Catalog and hosting
- The catalog offers the tools admins expect on a managed server ([#1705](https://github.com/rzvdaniel/automaton/issues/1705))
- Studio shows the exact DNS record for a custom domain and verifies it before requesting a certificate ([#2104](https://github.com/rzvdaniel/automaton/issues/2104))
- Automaton runs behind the Cloudflare proxy or a Cloudflare Tunnel ([#1712](https://github.com/rzvdaniel/automaton/issues/1712))

## Next

### Trust, security and recovery
- Releases and catalog entries are signed and builds are reproducible ([#1719](https://github.com/rzvdaniel/automaton/issues/1719))
- Automaton passes an external security audit and isolates apps from untrusted catalogs ([#1718](https://github.com/rzvdaniel/automaton/issues/1718))
- Backups are restored and checked automatically, and can go encrypted to any S3 storage ([#1721](https://github.com/rzvdaniel/automaton/issues/1721))

### Reach
- Automaton installs on home and office hardware like a Raspberry Pi or a mini PC ([#1723](https://github.com/rzvdaniel/automaton/issues/1723))
- Studio is accessible and available in several languages ([#1722](https://github.com/rzvdaniel/automaton/issues/1722))

## Later

### Scale
- An owner can run apps across several servers and regions, and move them between zones ([#1717](https://github.com/rzvdaniel/automaton/issues/1717))

Want something that is not here? [Open an issue](https://github.com/rzvdaniel/automaton/issues/new).
