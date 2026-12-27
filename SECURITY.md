# Security policy

## Supported versions

Only the latest release on the [Releases page](https://github.com/tether-works/IgnisDisc/releases) receives fixes.

## Reporting a vulnerability

Please report security problems privately, not in a public issue:

1. Open the [Security tab](https://github.com/tether-works/IgnisDisc/security) of this repository.
2. Click **Report a vulnerability** and describe the problem, the affected version, and how to reproduce it.

You will get a reply in the advisory thread. Fixes ship in a new release (published files are never replaced), and the
advisory is published once a fixed version is available.

## Verifying downloads

Every release lists SHA-256 checksums for its files, both on the release page and on
[ignisdisc.tetherworks.dev](https://ignisdisc.tetherworks.dev). Builds are not code-signed yet; compare the checksum
before running a file you downloaded from anywhere else.

## Code signing policy

Free code signing on Windows is provided by [SignPath.io](https://signpath.io), certificate by the
[SignPath Foundation](https://signpath.org) (application and CI pipeline configured; until a signed release is
published, compare the SHA-256 checksum above).

- **Committers, reviewers, and approvers:** [tether-works](https://github.com/tether-works) maintainers.
- Release builds are produced exclusively from tagged commits by `.github/workflows/release.yml` on GitHub-hosted
  runners, and changes from outside contributors are merged only after maintainer review.

## Privacy policy

IgnisDisc collects no telemetry, analytics, crash reports, or usage data, and it contacts nothing while it sits idle.
Ripping an audio CD in the app uses three online lookups that are **on by default**: MusicBrainz (with cover art),
AccurateRip and the CUETools Database. Each can be switched off, in the rip options or in Settings. Everything else
below happens only when you ask for it, except the drive list, which is fetched when a CD is ripped or an audio CD is
burned with direct drive commands. This is everything IgnisDisc sends or downloads:

- **MusicBrainz lookup** (audio CD ripping; *on by default* in the app's rip options, off unless you pass `--lookup`
  on the command line): an ID computed from the disc's table of contents (its DiscID) is sent to
  `musicbrainz.org` to fetch album and track titles. When a release was found and no cover file was chosen, the release's MusicBrainz ID is
  sent to `coverartarchive.org` (which redirects to `archive.org`) to download its front cover; turn off *Fetch
  cover art* or pass `--no-cover-lookup` to skip it.
- **AccurateRip check** (audio CD ripping; *on by default* in the app's rip options, off unless you pass
  `--verify-accuraterip` or run `detect-offset` on the command line): IDs computed from the disc's table of contents
  are used to download the matching checksum file from `accuraterip.com`.
- **AccurateRip drive list** (when a CD is ripped from a real drive, or an audio CD is burned with direct drive
  commands): a public list of drive models and their read offsets, `DriveOffsets.bin`, is downloaded from
  `accuraterip.com` over plain HTTP, because every drive reads audio slightly shifted. It is kept on your PC and
  downloaded again when it is a month old. The request names neither your drive nor your disc.
- **Cover art for the picture on an audio CD** (*off by default*: only with *Fill the empty space with a picture* and
  its online lookup switched on, or `burn-audio --fill-picture auto --lookup`): the album title and artist you typed are
  sent to `musicbrainz.org`, and the release found is used to fetch a cover from `coverartarchive.org`.
- **CUETools Database (CTDB) check** (audio CD ripping from a real drive; *on by default* since version 1.20, before
  that only when you turned it on. Turn it off with *Check and repair with CTDB* in the rip options or in
  Settings, or pass `--no-verify-ctdb` on the command line): before the disc is read, its table of contents
  (track start positions and lead-out) is sent to `db.cuetools.net` (`lookup2.php`) to download matching track and disc
  CRC-32 entries. No audio or personal data is sent. When the rip differs from the database, IgnisDisc downloads that
  entry's repair data (at most 376 KB, from the `cuetools.net` address the entry names, usually `p.cuetools.net`) and,
  if it found a fix, looks the disc up in AccurateRip as described above to confirm it, even when the AccurateRip check
  is off. `--no-ctdb-repair` skips both. Upgrading from a version before 1.20 switches this check on once, even if it was
  off; when you turn it off after that, it stays off. `--no-verify-ctdb` stops this check only: the drive list above
  may still be downloaded.
- **Optional tool downloads** (only when you click *Install FFmpeg (1-Click)* or *Install par2 (1-Click)*): the
  program is downloaded from its project's GitHub releases. The par2cmdline-turbo archive's SHA-256 is pinned in
  IgnisDisc and any other download is refused before it is unpacked. ffmpeg comes from BtbN's rolling `latest` full
  ("gpl") build, which has no fixed hash IgnisDisc could pin; instead the `checksums.sha256` BtbN publishes in the same
  release is read first, and an archive that does not match it is refused before it is unpacked.
- **Subtitle tool download** (only when you click *Install subtitle tool (1-Click)* or run
  `install-subtitle-tool`): whisper.cpp 1.9.5 is downloaded from `github.com/ggml-org/whisper.cpp` releases and one
  speech model from `huggingface.co/ggerganov/whisper.cpp` at a fixed revision. Every file's SHA-256 is pinned in
  IgnisDisc; any other download is refused before it is unpacked or used. To pick the right build, the app reads the
  display adapter names and driver versions from the local Windows registry; nothing about them is sent anywhere.
  Making subtitles runs entirely on your PC: no audio or text leaves it.
- **Update check** (*off by default*): when you turn on *Check for updates on startup* or click
  *Check for Updates Now* in Settings, the app asks `api.github.com` for the latest IgnisDisc release. No personal or
  machine identifiers are sent.

All three ripping lookups can be switched on or off in the rip options and Settings; the choice is remembered.
