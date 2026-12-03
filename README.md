[![.NET](https://github.com/donid/MDnsHostAnnouncer/actions/workflows/dotnet.yml/badge.svg)](https://github.com/donid/MDnsHostAnnouncer/actions/workflows/dotnet.yml)

# MDnsHostAnnouncer

MDnsHostAnnouncer allows you to create alias names for hosts in a local network

This tool is currently only tested with a FritzBox (Firmware 7.29 or 7.62) as DNS server.

I haven't found a way to create an alias (or CNAME) for a network device (PC, notebook etc.)
in the FritzBox web-ui for DNS. But I saw a comment in an Internet forum, where someone
claimed that the FritzBox listens to mDNS (MultiCastDNS) announcements and "integrates" them into its own list of hosts.

I couldn't find detailed documentation for this behavior, only a statement from AVM that
"the Fritz!Box supports mDNS, but not Bonjour".

Example usage:
If you have a physical machine named 'AlwaysOnSrv' an run the following command on it:

*MDnsHostAnnouncer DatabaseSrv*

You can now use the name 'DatabaseSrv' instead of 'AlwaysOnSrv' in ping commands or
http requests, or anywhere else.

Specify aliases without the `.local` suffix (a dot is not allowed in an alias anyway).
When using an alias in OS commands like "ping", the plain name (or e.g. `DatabaseSrv.fritz.box`) might be resolved via DNS,
which may give a different result, e.g. if the same name also exists in the DNS server's own
host list. If you want to ensure mDNS resolution, use the `.local` suffix
(`ping DatabaseSrv.local`).

According to my experiments the FritzBox will "forget" the "mDNS entries" in
its host list after about 6 hours - newer tests showed that entries can be "lost" after a few seconds! So it can be a better alternative to always use `.local` instead of `.fritz.box`

To keep the alias alive, the announcement can be repeated periodically. The program then
runs until it is stopped with Ctrl+C. The interval is given in seconds (`-r` for short):

*MDnsHostAnnouncer DatabaseSrv --repeat 3600*

Multiple aliases can be defined in a YAML file (`-f` for short), which maps IP addresses
or host names to comma separated alias names:

*MDnsHostAnnouncer --file aliases.yaml --repeat 600*

```yaml
aliases:
  "192.168.1.1": "dbsrv, wikisrv"
  "192.168.1.50": "mailsrv"
  "nas.fritz.box": "backupsrv"
  "interface:Ethernet": "notebook"
```

A host name is resolved to its IPv4 address(es) via DNS before the alias is announced.
With `--repeat` it is resolved again for each announcement, so the alias follows the host
when its IP address changes (e.g. a DHCP client). If a host name can't be resolved, its
alias is skipped for that announcement.

A target of the form `interface:<name>` stands for the IPv4 address(es) and the link-local
IPv6 address(es) (`fe80::…`) of a network interface of the machine running MDnsHostAnnouncer. Use the name that the operating system shows,
e.g. `Ethernet` or `Wi-Fi` on Windows (see `ipconfig` or `Get-NetAdapter`), or `eth0` on
Linux (see `ip link`). The name is not case-sensitive. Like a host name, the addresses are
read again for each announcement. If the interface doesn't exist, isn't up or has neither an
IPv4 nor a link-local IPv6 address, its alias is skipped for that announcement.

On Linux, Avahi can publish an alias too, but only for a fixed address:
`avahi-publish -a <name> <address>` takes a literal IPv4/IPv6 address and has no option to
follow address changes, and `/etc/avahi/hosts` holds static mappings as well. When the address
changes (e.g. a new DHCP lease), the alias has to be published again by hand or by a script.
With a host name or `interface:<name>` target and `--repeat`, MDnsHostAnnouncer picks up the
new address by itself.

Side note: avahi-daemon sends unsolicited announcements only when a record is published or
changes. It does not repeat them periodically. Clients that still need a record query again
at 80% of its TTL (about 96 s for a 120 s TTL), and Avahi answers. A device that only listens,
and doesn't query again, may therefore forget the entry.

Note: an alias can be listed for more than one IP address (or host name) in the YAML file,
and for more than one IP address on the command line. This is meant for a single machine
with several addresses, e.g. a notebook connected via Ethernet and Wi-Fi. Don't use it for
different machines, because clients will just pick one of the addresses:

```yaml
aliases:
  "192.168.1.20": "notebook"   # Ethernet
  "192.168.1.21": "notebook"   # Wi-Fi
```

If you want to see what is happening in your network with regards to mDNS you can use this project (part of the library that MDnsHostAnnouncer uses):

<https://github.com/richardschneider/net-mdns/tree/master/Browser>

## Version history

- **0.3** – YAML targets of the form `interface:<name>` announce the IPv4 and link-local
  IPv6 addresses of a local network interface, read again for each announcement.
- **0.2** – Aliases from a YAML file (`--file`), for IP addresses or host names (resolved via
  DNS for each announcement). Repeated announcements (`--repeat`). More than one IP address per
  alias. Targets .NET 10.
- **0.1** – Announces a single alias, given on the command line, for the current host or
  given IP addresses.
