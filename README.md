# IgnisDisc Optical Studio

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20x64-lightgrey.svg)]()
[![.NET](https://img.shields.io/badge/.NET-10-blue.svg)](https://dotnet.microsoft.com/)

A free, open-source CD and DVD burning and mastering tool for Windows 10 and 11, with a WPF desktop app
(`IgnisDisc.exe`) and a scriptable command-line tool (`ignisdisc-cli.exe`). It burns through Windows' own
burning API (IMAPIv2) and IgnisDisc's own SCSI MMC drive commands, reads discs through SCSI pass-through, and ships a virtual optical drive so the whole
pipeline can be tested without hardware or blank media.

> Internal project and namespace names still use `CdBurner.*`; the product name is IgnisDisc.

---

## What works today

<!-- SUPPORT-TABLE-START -->
| Feature | Physical drives | Virtual drive | Notes |
| --- | :---: | :---: | --- |
| Burn data disc from files / folders | ✅ | ✅ | ISO 9660 + Joliet + UDF bridge; UDF 1.02 by default, 1.50 to 2.60 on request (`--udf-rev`). With the Windows writer (`--windows-writer`; since 2026-12-07 the default only for dual-layer DVD and Blu-ray data discs) on real discs on one drive (LG GP60NB50), every file read back identical: a CD-RW, a DVD+RW, a DVD-R and a DVD+R (two sessions each on the DVD-R and DVD+R), and a dual-layer DVD+R holding 5.5 GB across both layers (Windows puts the layer break at half the data). A DVD-RW (Ritek) too, with one difference: Windows' writer formats a blank DVD-RW for overwriting before it writes, so it is never left open for more sessions (the burn says so when that was asked for); every file identical, also after writing it over past the part formatted first. On a second drive (Lite-On iHAS124), a data CD-R (206 MB, 497 files) read back identical. On a third drive (LG BP50NB40), a single-layer BD-RE (6.6 GB, including a file over 4 GiB) read back identical |
| Burn an existing `.iso` | ✅ | ✅ | |
| Create `.iso` image files | ✅ | — | Validated against an independent reader (DiscUtils) in the test suite |
| Verify after burn | ✅ | ✅ | Reads every sector back and compares it with the image. The drive is told to read the disc itself, not its memory, where burn data can still be held; `--strict-verify` does that for every read. Damage is reported by file |
| Hash lists on data discs (`SHA256SUMS` / `BLAKE3SUMS`) | ✅ | ✅ | Optional (`--sha256sums`, `--blake3sums`, or checkboxes on the Data Disc screen); written to the disc root and checked file by file after the burn |
| Rip data disc to `.iso` / `.bin` + `.cue` | ✅ | ✅ | |
| Burn audio CD (Disc-at-Once / Track-at-Once) | ✅ | ✅ | WAV, FLAC (built-in decoder, incl. 24-bit / hi-res / surround), MP3/M4A via Media Foundation; `.cue` sheets (per-track or single-file albums) and `.m3u`/`.m3u8`/`.pls` playlists; loudness leveling or an optional -18 LUFS normalisation with a -1 dBTP limiter, crossfade, preview, printable jewel-case insert. Opus, Ogg and MP3 can also be decoded through the optional ffmpeg download, trimmed to the exact length for gapless albums; that FFmpeg decoding and the -18 LUFS normalisation have only been tested on files and the virtual drive, with one 2021 ffmpeg build, not on a burned disc |
| Burn / verify / convert legacy images | ✅ | ✅ | Nero `.nrg`, Alcohol 120% `.mdf`/`.mds`, CloneCD `.ccd`/`.img`, incl. Mode 2 / XA; streamed, no size limit. DiscJuggler `.cdi` (v2, v3, v3.5) is read as well, checked only on hand-built files that follow the published layout, not on an image made by DiscJuggler; the first data track is used |
| Disc copy (one or two drives, multi-copy) | ⚠️ | ✅ | Swap prompts between copies; audio CDs copied track by track. A mixed-mode CD (data track first, then audio) is copied whole with direct drive commands turned on, otherwise only its audio; done on one real drive (LG GP60NB50, copying a CD-RW to a CD-R and a CD-R to a CD-R). An Enhanced CD (audio session, then a data session) is copied whole with direct drive commands on; that copy has run only in the built-in drive simulator. The source audio is read with error checks and re-reads, and a copy stops before writing when sectors still read wrong |
| Rip audio CD to `.wav` / `.flac` / `.mp3` / `.opus` / `.m4a` + `.cue` | ✅ | ✅ | Reads the real TOC and CD-Text; optional MusicBrainz track names, release year and front cover (Cover Art Archive). When MusicBrainz lists editions that name tracks differently, the rip stops before reading the disc and asks which edition you have. Files can go straight into a library folder (`Artist\Album (Year)\NN - Title` by default, or your own naming template), in several formats from one rip, with `folder.jpg` and a `.cue` per album; MP3 can be constant bitrate or VBR (V0-V9). `convert-audio` (and the app's Convert Audio tab) converts files already on disk, keeping their tags and cover. AAC uses the encoder built into Windows; FLAC, MP3 and Opus use the optional ffmpeg download (no encoder is bundled). Ripping has run on a real drive (LG GP60NB50): tracks from CD-Rs and a CD-RW burned by IgnisDisc came back identical to the source audio. Ten pressed CDs were ripped to MP3 on an LG BP50NB40 (2026-12-26): 83 of their 84 gaps (INDEX 00 marks in the `.cue`) were in the same place as in a separate reading of the raw sub-channel; the other differed by one frame (1/75 s) where that reading had an unreadable frame. The two discs with CD-Text showed their real track names. Audible audio before track 1 and pre-emphasis have not been read from a pressed disc yet. Encoders other than MP3 are tested on the virtual drive only; the built-in FLAC decoder (used for burning) is also checked against files made by the official flac 1.5.0 encoder |
| AccurateRip verification + read-offset correction | ✅ | ✅ | Detects your drive's offset from a disc in the AccurateRip database. With the right offset, 8 of 10 pressed CDs ripped on an LG BP50NB40 matched AccurateRip on every track; the other two were a disc with read errors and one with only a few, conflicting entries. Rips are also compared with the CUETools Database (CTDB); one that differs is repaired from CTDB parity, and the fix is kept only when AccurateRip then matches. The check is on by default since version 1.20; `--no-verify-ctdb` or the check box turns it off. The disc with read errors was repaired this way on 2026-12-26: 45 sectors the drive could not read cleanly, 4,618 samples corrected in two tracks, and all 13 tracks then matched AccurateRip. On 2026-12-27 the same disc was ripped twice more with default options and no read offset set: the drive misread it differently each time, and both repaired rips have identical audio. That is one damaged disc on one drive; damage beyond what the parity can correct is reported and the files are left as they were read |
| Secure audio ripping (C2 error pointers + re-reads) | ✅ | ✅ | Flags suspect sectors; can be slow on badly scratched discs |
| Archive Studio: span folders across discs | ✅ | ✅ | SHA-256 manifest on every disc; optional PAR2 recovery data (needs `par2.exe`) fills the space left on each disc, split over an inner, middle and outer zone with a copy of the volume descriptor in each; `recover` copies the files off a damaged archive disc and rebuilds them, also with sector 16, the first UDF anchor and one whole zone destroyed (tested on images). Optional cross-disc Reed-Solomon parity discs (`archive-stage --parity-discs <k>`, `archive-rebuild`, or Archive Studio) can rebuild up to k completely lost discs from the remaining discs in the set; tested on staged folders and the virtual drive only, not on real burned discs. An archive burn can also write a HEALTH.json and HEALTH.svg report, and `check-disc --compare` sets a later read against it; this has only been tested on the virtual drive, not run on a real drive |
| Quick / full erase of rewritable media | ✅ | ✅ | |
| Re-burn a used DVD+RW / DVD-RAM | ✅ | ✅ | Asks before replacing the files on the disc (`--overwrite` on the command line); finalized CD-RW / sequential DVD-RW require `erase` first; a DVD-RW written by Windows' writer is in overwrite mode and is written over like a DVD+RW; DVD-RAM has run in the drive simulator only (a real-disc test will not be done: the medium is out of production) |
| Surface scan | ✅ | ✅ | Per-track Full TOC (`0x02`) scan skips unrecorded multi-session gaps and auto-selects 2352B raw mode on audio tracks |
| Append a session (multi-session) | ✅ | ✅ | Open and appended sessions omit UDF 1.02 so Windows mounts Joliet across all sessions; names longer than 64 characters are shortened there, and the burn result says so. With the Windows writer on real discs: a DVD-R and a DVD+R, two sessions each, every file of both sessions identical; the DVD+R showed the new session at once, the DVD-R only after the disc was put back in |
| Bootable discs (El Torito BIOS + UEFI) | ✅ | ✅ | Hybrid BIOS + UEFI Boot Catalog verified via physical burn, readback, and rip; boot behaviour depends on your loaders |
| DVD-Video authoring | ⚠️ | ✅ | Requires `ffmpeg.exe` (the 1-click download). HDR movies (BT.2020 with PQ or HLG, as in 4K Blu-ray copies) are tone-mapped to standard range with FFmpeg's zscale and tonemap filters, which the 1-click build has; before 2026-11-26 they came out grey and washed out. The conversion was checked on frames of a 4K HDR10 film; no HDR movie has been put on a DVD yet. Long movies are compressed to fit: before converting, the DVD-Video screen reads each movie's running time and says whether they fit a 4.7 GB DVD at full quality, compressed (with the video bitrate and how it will look), only on a dual-layer DVD, or on no DVD at all (Burn is then off). When a 4.7 GB DVD would have to compress and a dual-layer DVD would keep a clearly higher bitrate, it offers both (for example 3,587 kbps or full quality for a 2 h 20 min film), and a burn is refused before converting when the disc in the drive is too small. Each film becomes a title with a chapter every 5 minutes, English subtitles from an `.srt` beside it (or generated with the optional subtitle tool; the DVD-Video screen shows each movie's subtitle source with *Choose .srt...* and *No subtitles*), and a title menu with a still from each film and Play / Play with subtitles buttons. The navigation tables follow libdvdread's structures and were checked with libdvdnav (mpv, VLC). Played on one stand-alone player so far, an Xbox Series X: a film with menu, chapters and subtitles on a DVD+RW, and two films on a dual-layer DVD+R played across the layer change. Discs authored before 2026-11-14 did not play there. The authoring options (autoplay, action after a film, chapter interval, subtitles, video quality, title menu, multi-page title menus beyond 8 titles, per-title chapter submenus, custom menu styling and background audio, and multiple audio or multi-language subtitle tracks per title) have been checked in the test suite only; no disc made with a non-default choice or these options has been burned or played in a stand-alone player yet |
| Generate subtitles for DVD-Video (speech recognition) | ⚠️ | — | Optional 1-click download, nothing bundled: whisper.cpp 1.9.5 and its models, every file pinned by SHA-256 (`install-subtitle-tool`, or the button on the DVD-Video screen). On a PC with an NVIDIA GPU and driver 551.61 or newer it gets the CUDA build and the large-v3-turbo model (2.3 GB download). With an AMD or Intel GPU instead, integrated graphics included, it gets a Vulkan build of the same whisper.cpp source and the large-v3-turbo model (1.6 GB download): whisper.cpp publishes no Windows GPU build for these, so IgnisDisc's own GitHub workflow builds it, with a build provenance attestation. Any other PC gets the processor build and the smaller base model (160 MB). Measured on one PC, on an 86-minute animated feature with English dialogue, against its human-made subtitles: on an RTX 3090, 3.3 min from movie file to .srt (26 times real time) with a word error rate of 24.9%; processor build only (16-core desktop processor, base model), 3.4 min and 34.3%. Through the Vulkan build, speech recognition alone (from the extracted audio) took 18.1 min on Intel UHD Graphics 770 integrated graphics (26.0%), and 60 s on the RTX 3090 (26.1%; the CUDA build took 56 s on the same audio). The Vulkan build has not been run on an AMD GPU yet. The large model on that processor ran at 1.7 times real time (178 s for 5 minutes, about 50 minutes for this film), so the better model needs a GPU. The error rate counts wording the human subtitles shorten too; an invented place name was never heard right. The subtitles are machine-generated: check them before relying on them. `burn-dvd --generate-subtitles` ("Generate subtitles" on the DVD-Video screen) makes them for movies with no .srt beside them and puts them on the disc as its subtitle track. Authored end to end on the test PC from a 5-minute excerpt: the generated lines appear as the DVD subtitle track and on the menu's "Play with subtitles" button. A full-length film with generated subtitles was burned to a worn DVD+RW on one drive (LG GP60NB50, 2026-11-14), but the read-back check of that disc failed, so it is not counted as a good burn; no disc with generated subtitles has been played in a stand-alone player yet. Muxing the subtitle track needs a recent FFmpeg (the 1-click download): a 2021 build crashed on it |
| Blu-ray (BD-R / BD-RE) | ⚠️ | — | Single-layer BD-RE and BD-R SRM on one drive (LG BP50NB40, USB) with the experimental direct writer (`--native`): a new, unformatted BD-RE was formatted by the drive and written (6.6 GB), then written over twice (7.5 GB, and a 21.8 GB Blu-ray Video image; `--streaming` ran at 2.07x instead of 0.88x); a blank Verbatim BD-R SRM was written in full (22.49 GB Blu-ray Video image) and finalized directly (`110b`); every finished run passed read-back and hashed identical across all files through Windows, files over 4 GiB included. Windows' own writer wrote that BD-RE too (6.6 GB at 0.89x, every file identical; the direct writer with streaming writes was 2.3 times as fast). M-DISC BD-R and every multi-layer disc (BD-R DL, BDXL 100 and 128 GB, which the direct writer handles in the drive simulator) have not been written on a real drive yet. Blu-ray discs are recognised (type, size, layers) and archive sets can be planned for them |
| Blu-ray Video (BDMV) and AVCHD authoring | ⚠️ | ✅ | `author-bdmv` and the *Blu-ray Video (BDMV)* mode of the DVD-Video screen make a `BDMV` + `CERTIFICATE` folder or a UDF 2.50 `.iso` (with one-click disc burning from the screen). Requires an `ffmpeg.exe` with the libx264 encoder (1-click install gets the full build). HDR movies (BT.2020 with PQ or HLG, as in 4K Blu-ray copies) are tone-mapped to standard-range BT.709 with FFmpeg's zscale and tonemap filters. H.264 High profile level 4.1 with x264's Blu-ray constraints and AC-3 (stereo or 5.1 640 kbps with Blu-ray `0xFD` extended PES and ATSC PMT descriptors) or LPCM audio, muxed into 192-byte BDAV packets with `index.bdmv`, `MovieObject.bdmv`, playlists, clip info, backups, `CERTIFICATE/id.bdmv`, source/interval chapters, fit-to-disc bitrate planning, PGS subtitles (`.srt`, `.sup` passthrough, embedded MKV PGS import, or speech recognition), and HDMV Interactive Graphics Top Menu / scene-selection pages. AVCHD uses 8.3 names and version 0100 files for DVD-R / DVD+R DL. Checked structurally in the test suite and locally with VLC (`libbluray`). On real discs: a 21.8 GB BD-RE with the fixed table layout played video on a PlayStation 5 (2026-11-28) but had no sound (before the `0xFD` / PMT AC-3 fix) and no menu; an updated 22.49 GB Verbatim BD-R (fixed 5.1 AC-3, 1-page Top Menu, 48 chapters, PGS `.sup` track) burned and SHA-256 verified 16/16 identical on 2026-11-28, with console playback of the updated disc still awaiting owner test. Multi-page scene-selection menus and AACS/BD-J remain untested on a stand-alone player |
| Burn with direct drive commands (experimental) | ⚠️ | ✅ | Audio CDs Session-at-Once and data/video discs without the Windows writer (`--native` on the command line, or "Direct drive commands" in the app — on by default in the app for audio CDs, falling back to the Windows writer if the drive does not offer Session-at-Once, for dual-layer DVD-Video, and, since 2026-12-07, for data discs and images on CD-R, CD-RW, DVD-R, DVD+R, DVD-RW and DVD+RW, in the app (Data Disc, Disc Image and Archive screens) and with burn-data and burn-iso; when the direct writer stops before writing (a drive without Track-at-Once, a quick-erased DVD-RW that cannot be left open) the Windows writer burns the disc instead and says why; a Settings switch, or --windows-writer on the command line, turns this default off; dual-layer DVD and Blu-ray data discs and single-layer DVD-Video use the Windows writer unless asked); the disc is always read back and compared. Most burns have run on one drive (LG GP60NB50), on CD-R, CD-RW, DVD-R, DVD-RW, DVD+R, DVD+RW and dual-layer DVD+R. A second drive (Lite-On iHAS124) has written a data CD-R this way (206 MB, 497 files, every file identical), two audio CD-Rs Session-at-Once (17 tracks with CD-Text after a test write, 2026-11-30; 9 tracks with the write-offset correction, 2026-12-07, where a rip with the drive's read offset gave back every sample of the source), and on 2026-12-07 a DVD-R (1.52 GB, a test write first), a DVD+R (972 MB, finalized) and a new DVD+RW (formatted by the drive, 1.17 GB, then written over with 384 MB): every file identical through Windows each time. Mixed-mode CDs (a Mode 1 data track, then audio) from a `.cue` file too: a CD-RW, where Windows read the data track's files back identical, and a CD-R with the write-offset correction on (2,001 data sectors, then 78 minutes of audio, 2026-11-21): the table of contents, CD-Text, data track and every audio sample read back identical after a careful re-read of two sectors, and all 154 files hashed identical through Windows. A Mode 2 / CD-ROM XA data track (`MODE2/2352` or `MODE2/2336`) as track 1 has run only in the drive simulator, not on a real disc. Blank single-layer DVD-R, DVD-RW and DVD+R can also be written this way. A further session on a CD-R, CD-RW, DVD-R, DVD-RW or DVD+R left open is added the same way: on real discs on the same drive, three sessions each on a CD-RW, a CD-R and a DVD+R and four on a DVD-R, every file of every session identical (the first DVD-R try was refused with nothing written, because the drive rejects the writer's old track query on DVD; fixed before these runs); on a DVD-RW too, which must be fully erased before it can be left open: a second session added and the disc closed, every file of both sessions identical (Windows showed the new session after the disc was put back in). On real hardware so far two DVD-Rs on the same drive (Verbatim): one closed in one pass (372 MB), one left open, after which Windows' own writer added a second session; every file of each session identical when read through Windows. Two DVD+RWs too (Verbatim, 372 MB each, every file identical): a used one written over with leave to replace its data, and a new one, formatted first by the drive. A single-layer DVD+R too (Verbatim, 198 MB, finalized by the drive, every file identical). A DVD-RW too (Ritek): closed in one pass after a quick erase (63 MB; the drive took 6 minutes to close it), left open after a full erase (200 MB), and in overwrite mode written over past its formatted part, which the writer expanded first (230 MB); every file identical each time. A DVD-Video disc was written to a used DVD+RW this way too (a 60 s test card, 44 MB): every sector read back and the title decodes in full, this test card was not played in a stand-alone player (a later film disc was; see DVD-Video authoring). A dual-layer DVD+R too (Verbatim, the Ubuntu 26.04 image, 6.5 GB, with the layer break moved to where it was asked for; the drive reported it there and the disc's SHA-256 equalled the image). A two-film DVD-9 (103 and 86 minutes) went onto a dual-layer DVD+R the same way, with the layer break on the cell where the second film starts: every sector read back, the drive reported the break there, and an Xbox Series X played through the first film into the second across the layer change without a stop. On a third drive (LG BP50NB40, a USB Blu-ray writer) a single-layer BD-RE (formatted by the drive, written 6.6 GB, then overwritten twice up to 21.8 GB) and a single-layer Verbatim BD-R SRM (22.49 GB written and finalized directly with `110b`); each finished run read back right and every file hashed identical through Windows. Dual-layer DVD-R (layer jump recording, on drives that offer it), DVD-RAM (a real-disc test will not be done: the medium is out of production), M-DISC BD-R and multi-layer Blu-ray (BD-R DL, BD-RE DL/XL, BDXL 100 and 128 GB), leaving an audio CD open for a second data session (CD-Extra), that session's optional Blue Book layout (off by default: CD-ROM XA Mode 2 Form 1 with CDPLUS/INFO.CDP and PICTURES), the optional Audio CD PAR2 recovery session (`--recovery-session` / `rip-audio --repair`), and CD-R overburning (`--allow-overburn`) have run only in the built-in drive simulator, not on a real disc. Dual-layer DVD-R on a drive without layer jump recording still uses the Windows writer |
| CD-Text / ISRC on burned audio CDs | ⚠️ | ✅ | The Windows writer cannot write lead-in CD-Text. The direct writer (on by default on the Audio CD screen when the drive offers Session-at-Once, or `--native` on `burn-audio`) writes CD-Text, ISRC and catalog codes, then reads the disc back and compares it. Run on real hardware on two drives: in the LG GP60NB50 a CD-RW and a CD-R, where CD-Text, ISRC and catalog codes and the audio all read back correctly, and in the Lite-On iHAS124 a 17-track CD-R with album and track CD-Text (2026-11-30), where the CD-Text and every audio sample read back correctly, the CD-Text also read correctly in an LG BP50NB40, and a car CD player showed the titles and played the gapless tracks without clicks. ISRC and catalog codes have not been checked in a stand-alone player |
| DVD+R book type (bitsetting) | ❌ | ✅ | An opt-in setting (`book-type --get/--set`, `--book-type`, and a checkbox on the burn screens) that sends vendor commands only to drives on a built-in allow-list and otherwise reports "not supported". Run only in the drive simulator so far; never tried on a real DVD+R |
| Test-write / simulation | ⚠️ | ✅ | With the experimental direct writer (`--native --test-write`): the whole burn with the laser off. Run on two drives: the LG GP60NB50 on CD-R and CD-RW (and on a Verbatim DVD-R, still blank after a reload), and the Lite-On iHAS124 on an audio CD-R (2026-11-30) and a Verbatim DVD-R (2026-12-07), which read blank straight after the test so the real write followed with no reload. DVD-RW only in the drive simulator so far; DVD+R discs have none. The Windows writer has no test write |
| Opt-in RS03 raw-sector ECC parity | ❌ | ✅ | PAR2 remains the primary mounted-filesystem default; RS03 is opt-in (`ecc-rs03 create|verify|repair`, or checkboxes in Archive Studio and Disc Image Studio). Supports standalone `.ecc` files (safe for any image, including rewritable media) and augmented write-once `.iso` images with an explicit rewritable-media guard. Tested in the test suite and virtual drive only (including LBA 0-64 wipes and multi-track burst erasures), not burned or verified on a real disc; interoperability against upstream `dvdisaster` is not yet verified |
<!-- SUPPORT-TABLE-END -->

✅ supported · ⚠️ works but needs more real-hardware testing · ❌ not available on physical drives yet

Reading from physical drives uses SCSI pass-through when Windows allows it and falls back to standard volume reads
(data) or `IOCTL_CDROM_RAW_READ` (audio) otherwise, so no administrator rights are needed.

---

## Install

Download `IgnisDisc-Setup.exe` (per-user install, no admin rights) or the portable `.zip` from the Releases page.
The builds are not code-signed yet, so Windows SmartScreen may show a warning on first run; check the SHA-256 checksum
listed on the release page first. IgnisDisc has no telemetry. It goes online to look up an audio CD
(MusicBrainz titles and AccurateRip checksums — both on by default when ripping and switchable off; CUETools Database
(CTDB) checksums and repair data — on by default when ripping since version 1.20,
and switchable off), to fetch AccurateRip's list of drive read offsets when an audio CD is ripped or burned with direct
drive commands, to download an optional tool you ask for, and, if you turn it on, to find a cover for a picture on an
audio CD or to check GitHub for a newer release. [SECURITY.md](SECURITY.md) lists exactly what is sent.

---

## Command-line usage

```text
ignisdisc-cli <command> [options]

  drives [--json]                              List optical drives (physical and virtual)
  media-info --drive <id>                      Disc status, capacity, sessions, speeds
  build-iso  --input <folder> --output <file.iso> [--label <vol>] [--udf] [--joliet]
             [--boot-bios <img>] [--boot-uefi <img>] [--fixed-time <unix|iso8601>] [--sha256sums]
             [--blake3sums] [--udf-rev <1.02|1.50|2.00|2.01|2.50|2.60>]
                                               --udf-rev picks the UDF revision (default 1.02; 2.50/2.60 add the
                                               metadata partition BD-Video needs);
                                               --fixed-time (or SOURCE_DATE_EPOCH) gives byte-identical images;
                                               --sha256sums adds a root SHA256SUMS that `sha256sum -c` can check;
                                               --blake3sums adds a BLAKE3SUMS that `b3sum -c` can check
  burn-iso   --drive <id> --iso <file.iso|.nrg|.mdf|.mds|.ccd|.img|.cdi> [--speed <X|max>] [--no-verify | --strict-verify] [--no-close] [--no-burnfree] [--overwrite] [--post-action none|eject|sound|eject-sound|shutdown]
             [--native [--test-write | --test-first] [--layer-break <sectors>] [--log-dir <folder>]]
  burn-data  --drive <id> --input <folder> [--label <vol>] [--speed <X|max>] [--udf] [--joliet]
             [--boot-bios <img>] [--boot-uefi <img>] [--no-verify | --strict-verify] [--no-close] [--append] [--no-burnfree] [--overwrite] [--post-action none|eject|sound|eject-sound|shutdown] [--fixed-time <...>]
             [--sha256sums] [--blake3sums] [--udf-rev <...>] [--fill-picture <file.png> [--disc-preset <id>]] [--native [--test-write | --test-first] [--layer-break <sectors>] [--log-dir <folder>]]
  burn-audio (--drive <id> | --plan-only) (--tracks <a.wav,b.flac,album.cue,list.m3u,...> | --tracks-file <file.json>) [--title <album>] [--artist <name>]
             [--songwriter <name>] [--upc <13digits>] [--speed <X|max>] [--dao] [--pregap <frames>] [--normalize] [--rms-level] [--loudness track|album|off] [--crossfade <sec>]
             [--no-cd-text] [--no-burnfree] [--post-action none|eject|sound|eject-sound|shutdown] [--allow-damaged] [--native [--test-write | --test-first] [--recovery-session | --fill-picture <picture>|auto [--lookup]] [--write-offset <n|auto>] [--log-dir <folder>]]
  burn-dvd   --drive <id> --video-ts <folder|movie> [--label <vol>] [--menu-title <title>] [--no-menu] [--standard ntsc|pal] [--aspect 16:9|4:3] [--chapters <sec>] [--dual-layer]
             [--generate-subtitles [--subtitle-language <code|auto>]] [--speed <X|max>] [--no-verify] [--no-burnfree] [--overwrite] [--fill-picture <file.png>|auto] [--post-action none|eject|sound|eject-sound|shutdown]
             [--native [--test-write | --test-first] [--log-dir <folder>]]
  burn-queue --drive <id> --images <f1.iso,f2.iso,...> [--speed <X|max>] [--no-verify | --strict-verify] [--no-close] [--no-burnfree] [--overwrite] [--continue-on-error] [--wait-minutes <n>] [--post-action none|eject|sound|eject-sound|shutdown]
  image-info --image <file.iso|.nrg|.mdf|.mds|.ccd|.img|.cdi|.bin|.cue>
                                               Inspect a disc image's format, payload offset, sectors, and tracks
  convert-image --input <file> --output <file> [--cue <file.cue>] [--overwrite]
                                               Convert legacy disc images (NRG/MDF/MDS/CCD/IMG/CDI) or BIN+CUE to ISO, or ISO/legacy to BIN+CUE
  author-dvd --input <folder|movies> --output <folder|file.iso> [--label <vol>] [--menu-title <title>] [--no-menu] [--standard ntsc|pal] [--aspect 16:9|4:3] [--chapters <sec>] [--dual-layer]
             [--generate-subtitles [--subtitle-language <code|auto>]] [--overwrite]
                                               Author a DVD-Video VIDEO_TS folder or ISO without burning
  author-bdmv --input <movie[;movie...]> --output <folder|file.iso> [--target bluray|avchd] [--video-format 1080p|1080i|720p] [--audio ac3|lpcm] [--video-bitrate <kbps>] [--chapters <none|sec>]
              [--subtitle-track <lang>:<file.srt>]... [--generate-subtitles [--subtitle-language <code>]] [--overwrite]
                                               Author a Blu-ray Video (BDMV) or AVCHD folder, or a UDF 2.50 ISO, without burning (file structure checked; a 2-minute test disc played on an Xbox and a PlayStation)
  jewel-cover (--tracks <files> | --tracks-file <file.json>) --output <file.html> [--title <album>] [--artist <name>] [--songwriter <name>] [--upc <13digits>] [--dao] [--pregap <frames>] [--overwrite]
                                               Generate a printable HTML CD jewel-case cover and tray inlay
  audio-plan (--tracks <files|.cue|.m3u|.pls> | --tracks-file <file.json>) [--title <album>] [--artist <name>] [--dao] [--pregap <frames>] [--normalize] [--rms-level] [--loudness track|album|off] [--crossfade <sec>] [--media 74|80]
                                               Show resolved audio CD track lengths, pre-gaps, normalization gain, and 74/80-min fit
  rip        --drive <id> --output <file.iso|file.bin> [--raw]
  rip-audio  --drive <id> --output <folder> [--format wav|flac|mp3|opus|aac[,...]] [--bitrate <kbps>] [--tracks 1,3,5] [--lookup]
             [--release <n|id>] [--library <folder>] [--naming <template>] [--mp3-bitrate <kbps> | --mp3-quality V0..V9]
             [--opus-bitrate <kbps>] [--aac-bitrate <kbps>] [--no-cover-lookup] [--no-folder-image] [--overwrite]
             [--read-offset <samples>] [--verify-accuraterip] [--no-verify-ctdb] [--no-ctdb-repair] [--no-secure] [--repair] [--continue-on-error] [--cover <image>]
                                               --repair rebuilds damaged audio from a session-2 PAR2 recovery session;
                                               exit code 2 when sectors may be wrong (still suspect or unreadable);
                                               tracks already in the folder are kept: the rip stops unless --overwrite is given
  convert-audio --input <file|folder>[;...] --output <folder> --format flac|mp3|opus|aac[,...] [--recursive]
             [--naming <template>] [--mp3-bitrate <kbps> | --mp3-quality V0..V9] [--opus-bitrate <kbps>] [--aac-bitrate <kbps>] [--overwrite]
                                               Convert audio files on disk, keeping tags and cover; never writes over an input
  detect-offset --drive <id>                   Find the drive's audio read offset (AccurateRip)
  copy-disc  --source <id> [--target <id>] [--copies <n>] [--speed <X|max>] [--raw] [--native [--log-dir <folder>]]
             [--allow-suspect] [--keep-image <folder>] [--wait-minutes <n>]
                                               Copy a disc with one drive (the tray opens, it waits for a blank) or two;
                                               stops before writing if source audio still reads wrong
  check-disc --drive <id> [--compare <file>]   Read a CD once with C2 error pointers: where it is weak (may skip); --compare sets it against a HEALTH.json
  archive-stage --input <folder> (--staging <folder> | --plan-only) [--media cd|dvd|dvd-dl|bd|bd-dl|bdxl|bdxl-ql]
             [--redundancy <min %>] [--no-fill]      Recovery data fills each disc; --no-fill keeps exactly that %
             [--keep-folders | --order size|path]    Largest-first packing (default); whole folders; or path order.
                                                     Every disc gets CATALOG.JSON and INDEX.HTML listing the whole set
  archive-burn --drive <id> --disc <staged disc folder> [--speed <X|max>] [--no-verify | --strict-verify] [--no-burnfree] [--overwrite] [--post-action none|eject|sound|eject-sound|shutdown]
             [--native [--test-write | --test-first] [--log-dir <folder>]] [--health-certificate]
                                               Burn one staged archive disc; --native uses direct drive commands; --health-certificate writes discNN.HEALTH.json + .svg (off by default)
  archive-verify --path <folder|drive>         Check an archive disc against its SHA-256 manifest
  recover (--drive <id>|--image <file.iso>) --out <folder>
                                               Copy a damaged archive disc's files out, rebuild them from its
                                               PAR2 recovery data and check them (exit code 2 if any are lost)
  repair-par2 --path <folder> [--delete-backups]
                                               Run PAR2 repair in place; keeps .1 backup copies unless --delete-backups is passed
  verify     --drive <id> --iso <file.iso|.nrg|.mdf|.ccd|.img|.cdi>
  verify     --drive <id> --cue <file.cue> [--title <album>] [--artist <name>] [--no-cd-text] [--write-offset <n|auto>]
                                               Check an audio or mixed-mode CD burned with --native against its .cue,
                                               without writing (track table, CD-Text, codes, every sample)
  erase      --drive <id> [--full]
  scan       --drive <id> [--block-size <sectors>] [--csv <file.csv>]
  book-type  --drive <id> [--set dvd-rom|dvd+r|dvd+rw|dvd+r-dl|dvd-r|dvd-rw|dvd-ram]
                                               Query or set the DVD+R / DVD+R DL book-type bitsetting on supported drives
  drive-report --drive <id>                    Build a drive compatibility report (capabilities and media ID)
  eject      --drive <id>                      Open the tray
  tools                                        Check availability of optional tools (ffmpeg, par2, whisper.cpp)
  install-ffmpeg [--plan-only]                 Optional download for FFmpeg (audio/DVD tools), SHA-256 pinned
  install-par2   [--plan-only]                 Optional download for par2cmdline (archival recovery), SHA-256 pinned
  install-subtitle-tool [--plan-only]          Optional download for subtitles: whisper.cpp and speech models, SHA-256 pinned
  settings (get | set <key> <value> | reset) [--settings-file <path>]
                                               Inspect, update, or reset IgnisDisc persistent settings
  check-update                                 Check GitHub Releases for a newer IgnisDisc version
  generate-subtitles --input <movie> [--output <file.srt>] [--language <code|auto>] [--ffmpeg <path>]
                                               Machine-generated subtitles by speech recognition (see below)
  load       --drive <id>                      Close the tray and wait until the drive is ready; on a drive that
                                               cannot close its own tray (a spring tray, as on slim USB drives) it
                                               sends nothing, says to push the tray in by hand and exits 1
  rosetta    ladder|build|burn [options]       Build or burn a Rosetta optical resolution ladder or hybrid archival disc
  disc-art   generate|preview|burn|calibrate|measure [options]
                                               Draw, preview, calibrate, measure, or burn a picture disc (CD, DVD, or BD)

`eject` and `load` have run on a real drive only on the motorised tray of a Lite-On iHAS124 (2026-11-19 to 21): `eject` opened the tray when clear (and returned `4/53/00` when the case blocked it or once after the tray was pushed shut by hand), and `load` closed itself and came ready 10 to 18 s later; on a spring tray `load` cannot close the tray.

Every command accepts --json for machine-readable output. --drive takes a drive letter (e.g. D:) or the ID
shown by `drives`.
```

`--udf` / `--joliet`: by default an image contains ISO 9660, Joliet and UDF. Passing either flag limits the image to
ISO 9660 plus the file systems you name.

Verify (on by default; `--no-verify` skips it): after the burn every sector is read back and compared with the image. A drive can answer a read from
its own memory instead of the disc, so the check tells it to read the disc itself (the FUA bit) wherever burn data
can still be in that memory: the last part written and the start of the disc, each twice the size of the buffer the
drive reports. The rest is read normally. `--strict-verify` sets that bit on every read instead; it leaves nothing
to the drive's buffer size, and is several times slower (measured on one USB DVD writer: 1.2 MB/s against 3.5 MB/s).
The app has the same choice under Settings ("Strict verify").

Write speed (when `--speed` is not given, and in the app unless Settings says otherwise): the fastest speed the drive
writes at a constant linear velocity for the inserted disc, up to 16x for CD and 8x for DVD, taken from the drive's
own speed list. CAV and partial-CAV speeds rise towards the outer edge, so the drive keeps adjusting the laser; the
slowest speed is not automatically the best either. On a slim USB writer that offers CD-R at 10x CLV, 16x and 24x CAV,
this is 10x.
A small built-in table of media IDs caps that default for discs known to read weakly: the FORNET CD-R (ATIP 97m26s0x) from the batch that failed the read-back check on an LG GP60NB50 (see the status section below). The app reads the media ID when a disc changes and shows the reason next to the speed picker. The cap is tested with unit tests only, and the burn commands on the command line do not apply it yet.
`media-info` shows the choice and why; `--speed <X>`, `--speed slowest` and `--speed max` override it.

`--overwrite`: a used DVD+RW or DVD-RAM is rewritten from the start, so a burn replaces every file on it. Burns refuse
to do that unless you pass `--overwrite`. Sequential rewritable discs (CD-RW, sequential DVD-RW) cannot be overwritten
in place once finalized—run `ignisdisc-cli erase --drive <id>` before burning them again. Windows' writer formats a
blank DVD-RW for overwriting before it writes (seen on a real disc, with or without `--no-close`), so a DVD-RW it has
written is never left open for more sessions and is written over like a DVD+RW; the burn says so when `--no-close` was
asked for. An erase returns the DVD-RW to sequential mode.

`--native` (opt-in on the command line; in the desktop app, direct drive commands start on by default on the Audio CD screen—falling back to the Windows writer with a note if the drive does not report Session-at-Once—and turn on automatically on the DVD-Video screen while the movies need a dual-layer disc): burns the audio CD with IgnisDisc's own drive commands instead of Windows' burning
service, Session-at-Once. It writes CD-Text into the lead-in, ISRC and catalog (UPC/EAN) codes, pre-emphasis and
copy flags from a `.cue` sheet's `FLAGS`, the sheet's `INDEX 00` gap marks, and audio in front of track 1. After
writing it reads the whole disc back and compares the track list, the CD-Text, the catalog and ISRC codes and every
audio sample; the burn only
counts as a success if that check passes. It needs a blank CD-R or CD-RW and a drive that reports Session-at-Once,
and saves a log of every drive command under `%LOCALAPPDATA%\IgnisDisc\logs` (or `--log-dir`).

- `--native --test-write`: the same burn with the laser off; the disc stays blank.
- `--native --test-first`: a test write, then the real burn. Some drives keep showing the simulated session after
  a test write and refuse to record until the disc is reloaded (the LG GP60NB50 does). A drive that says it can close
  its own tray reloads the disc and goes on to the real burn; any other (slim drives with spring trays included) stops
  after the test and says so. The automatic reload has run only in the simulator. A Lite-On iHAS124 reported the disc
  blank again straight after the test write and went on to the real burn without a reload, on an audio CD-R (2026-11-30) and a DVD-R (2026-12-07).
- `--native --write-offset <samples|auto>`: the drive's write offset is corrected so that a rip with the drive's
  AccurateRip read offset gives the source back sample for sample. `auto` (the default) takes the read offset from
  AccurateRip's drive list (downloaded when needed) and the combined offset measured by earlier direct burns on the
  same drive; the first burn on a drive only measures it. `0` turns the correction off.

Status: experimental. On real hardware it has run mostly on one drive (an LG GP60NB50): test writes on CD-R and CD-RW, a
two-track CD-RW with CD-Text, a four-track CD-R with CD-Text, catalog and ISRC codes, pre-emphasis and copy
flags, gap marks and audio in front of track 1, and an eight-track MP3 album on several CD-Rs (the read-back check
failed on two discs of an old batch that read weakly towards the outer edge, and passed on a newer one; a secure rip
of each disc matched the source). A mixed-mode CD-RW (data track, then audio) and its copies on CD-R read back
identical to the source. The write-offset correction was checked on one CD-R in each of two drives (LG GP60NB50, and Lite-On iHAS124 on 2026-12-07 with 9 tracks, 34 minutes): an offset-corrected rip matched the source sample for sample. On the Lite-On, the secure rip (C2 pointers) of that disc also matched the plain rip in all 9 tracks; this drive reads C2 pointers only in the 296-byte layout for more than one sector at a time, which the rip now detects. Both drives read audio 6 samples late (AccurateRip's list) and land it 6 samples early, so both use a write offset of −6; a drive with a different offset has not been tried yet. On a mixed-mode CD the correction moves the audio part only; that ran on a real CD-R on 2026-11-21 (a Mode 1 data track of 2,001 sectors, then 78 minutes of audio, with the correction on): the table of contents, the CD-Text, the data track and every audio sample read back identical, after a careful re-read of two sectors near the outer edge, and all 154 files hashed identical through Windows. A Mode 2 / CD-ROM XA data track 1 is accepted but has run only in the drive simulator. Of other drives, a Lite-On iHAS124 has written one data CD-R this way (below) and one audio CD-R: 17 MP3 tracks (47 minutes, gapless, album and track CD-Text from the tags) on 2026-11-30, a test write then the real burn at 16x, and the read-back check found the track list, the CD-Text and all 125,672,064 samples identical. An LG BP50NB40 read the same CD-Text back correctly, and a car CD player showed the album and track titles and played through the gapless tracks without clicks. The rest have only been run against the built-in drive simulator.

Since 2026-12-07, CD-R, CD-RW, DVD-R, DVD+R, DVD-RW and DVD+RW data discs and images are burned with direct drive
commands by default: in the app the Data Disc, Disc Image and Archive screens tick "Direct drive commands" by themselves
while one of these discs is in the drive (your own tick wins), and `burn-data` and `burn-iso` pick it and say so. These
are the discs that have been written this way and read back identical on two drive models (LG GP60NB50 and Lite-On
iHAS124). On the Lite-On a data CD-R took 126 s against 338 s through Windows' writer; on DVD the speed was about the
same, and the gain is control: the speed comes from the drive's own list, a disc can be left open for more sessions,
and every sector is read back. On a DVD-RW it matters most: Windows' writer formats every blank DVD-RW for overwriting,
so it can never add a session to one; the direct writer leaves it open and adds the next session. Whenever the direct
writer stops before writing (a drive that does not offer Track-at-Once for a CD, a quick-erased DVD-RW the drive will
not leave open), Windows' writer burns the disc instead and the burn says why. Dual-layer DVD and Blu-ray data discs,
and single-layer DVD-Video, keep Windows' writer unless you ask. Settings → "Use direct drive commands where proven"
(or `ignisdisc-cli settings set directWritingByDefault false`) turns this off in the app; `--windows-writer` does so
for one command.

`--native` on `burn-iso` and `burn-data` (experimental, also "Direct drive commands" on the app's Data Disc and Disc
Image screens) writes the image to a blank CD-R or CD-RW with IgnisDisc's own drive commands: one Mode 1 data track,
Track-at-Once, at a speed picked from the drive's own list for that disc (by default its fastest constant-velocity speed up to 16x, or the `--speed` given,
rounded down to one the drive offers), never left to Windows. The disc is always read back sector by sector from the
disc itself afterwards, even with `--no-verify`. A blank single-layer DVD-R or DVD-RW is written Disc-At-Once (or in
packets when `--no-close` leaves it open) and a DVD+R in sequence, then closed or finalized; this DVD path has
run on one drive so far. On DVD-Rs: a test write, a 372 MB burn closed in one pass, and a disc left open to which
Windows' own writer then added a second session, every file of both sessions reading back identical. On a DVD+R: a
198 MB burn finalized by the drive, every file reading back identical. On a DVD-RW: 63 MB closed in one pass after a
quick erase (the drive took 6 minutes to close it) and 200 MB left open after a full erase, every file reading back
identical. Leaving a DVD-RW open needs a full erase first (`erase --full`, about 30 minutes at 2x): after a quick erase
the drive offers only the one-pass mode, and the burn stops before writing and says so. A CD-R, CD-RW, DVD-R or DVD+R
left open gets its next
session the same way, laid out from the disc's next writable address with the earlier files kept. On real discs on
the same drive: three sessions each on a CD-RW, a CD-R and a DVD+R, and four on a DVD-R, every file of every session
identical when read through Windows and straight from the drive, before and after reinserting the disc. A DVD-RW
left open gets its next session this way too, although Windows reports an open DVD-RW as a disc to write over: the
direct writer asks the drive itself. On a real DVD-RW a second session went 28,688 sectors after the first (as on
DVD-R) and closed the disc; all 13 files of both sessions read back identical, and Windows showed the new session
after the disc was put back in. Windows' own writer refuses that disc without `--overwrite`, because it would write
it over. A dual-layer DVD-R is written with layer jump recording when the drive offers it (simulator only so far). Any
other disc (dual-layer DVD-R on a drive without layer jump, a Blu-ray or dual-layer disc left
open) is burned by the Windows writer as before, and the result says so. A DVD+RW is
written from sector 0 (formatted first if it is new); one that holds data is only written over with `--overwrite`.
A used DVD+RW (written over) and a new one (formatted first) have been burned this way on real hardware. On a real used DVD+RW, a second burn without `--overwrite` was refused before anything was written, by the direct writer and by the Windows writer, and the first burn's files stayed identical.
A DVD-RW in overwrite mode and a DVD-RAM are handled the same way (a partly formatted DVD-RW is expanded first; a
never-formatted DVD-RAM is formatted first). A real DVD-RW that Windows' writer had formatted to 65,264 sectors was
expanded and written over with 230 MB, every file reading back identical; DVD-RAM has run only in the simulator and will not be tried on a real disc (the medium is out of production). A BD-R is written like a DVD+R and
finalized, and a BD-RE is formatted first when new and then written like a DVD+RW. The same commands cover the
multi-layer discs (BD-R DL 50 GB, BDXL 100 and 128 GB, multi-layer BD-RE): the layer count is read from the drive's BD
Disc Information, capacities are counted in 64-bit sectors, and a blank BD-R or an unformatted BD-RE can be formatted
with or without spare areas on request. On real hardware, a single-layer BD-RE (CMC Magnetics) has run on one drive (LG BP50NB40, USB, 2026-11-26): formatted from new and written (6.6 GB, including a file over 4 GiB) at 0.88x, then written over twice (7.5 GB, and a 21.8 GB UDF 2.50 Blu-ray Video image) using `--streaming` at 2.07x; read-back passed and every file hashed identical through Windows (Windows' own writer also wrote 6.6 GB at 0.89x, every file identical). A single-layer Verbatim BD-R SRM has also run on that drive (2026-11-28): a 22.49 GB Blu-ray Video image written at 2.07x and finalized directly with close function `110b`, read back in full, with all 16 files SHA-256 identical through Windows. M-DISC BD-R and all multi-layer Blu-ray discs (BD-R DL 50 GB, BDXL 100 and 128 GB, multi-layer BD-RE) have only run in the drive simulator, never on a real disc. On a dual-layer DVD+R the layer break is set before
writing: an image that fits on the first layer stays there, a larger one is split in half (the first layer never
smaller than the second), or the break goes where `--layer-break <sectors>` puts it (`burn-iso`, `burn-data`). On real
hardware: the Ubuntu 26.04 image (6.5 GB) on a Verbatim DVD+R DL with the break moved to 1,800,000 sectors; the drive
reported the break there afterwards and the disc's SHA-256 matched the image. For DVD-Video ("Direct drive commands" on
the DVD-Video screen, or `burn-dvd --native`), the break goes on a cell boundary read from the title sets' IFO files,
where players expect the layer change. On real hardware: two films (103 and 86 minutes, authored with `--dual-layer`)
on a Verbatim DVD+R DL with the break where the second film starts; an Xbox Series X played both, and playing on
through the end of the first film into the second crossed the layer change without a stop.
An audio CD written this way can be left open for a second session, and a data session can be added after it (CD-Extra); copying an Enhanced CD whole (audio session, then data session) works the same way. The data session can optionally use the Blue Book layout (`--blue-book`, or "Blue Book layout" in the app; off by default): CD-ROM XA Mode 2 Form 1 with `CDPLUS/INFO.CDP` holding the album and track titles, and a `PICTURES` folder. These, and the optional recovery-data session on an audio CD, have run only in the built-in drive simulator, not on a real disc.
The picture-disc and Rosetta commands (`disc-art generate/preview/burn`, `rosetta build/burn`, including the hybrid DVD-R with an archive inside and text pages outside, and the rim header, which `disc-art generate --rim-header` also draws on CD, DVD and BD-R picture discs, narrowing to the ring and refusing below 50x75 µm cells on CD and 26x34 µm on DVD and BD) have been tested on images and in the drive simulator. Picture discs have been burned on a real drive (LG GP60NB50, `disc-art burn --native`). 2026-11-18, a CD-RW with the uncalibrated `cd-80` geometry and a rim header: no picture showed, only fine concentric stripes (what an angle drift from an uncalibrated track pitch or speed looks like), and the read-back stopped partway. 2026-11-21, a Verbatim DVD-R with a coarse calibration target (Disc-At-Once, 2,295,104 sectors): every write was accepted and the drive closed the disc, but the read-back check stopped at the first sector (picture sectors are not ordinary readable data) and the band edges in a photo could not be placed well enough to save a calibration. 2026-11-22, the same CD-RW placed from a turn table measured by read timing instead of a photo (`disc-art measure`, then `--turn-map`; both experimental): the first recognisable picture, three rings, twelve spokes and two words in place in a phone photo, the spokes waved by about 2 degrees. Later CD-RW burns gave clock faces with sharp numerals and words in clock order, and a spoke pre-bent by 0.6 to 0.7 degrees per mm came out straight to 0.2 mm over 37 mm; the spokes of an unbent picture still lean by 1.6 to 3.4 mm and the cause is not found. On CD-RW the read-back check failed on picture sectors each time (one unreadable sector, or a few percent of samples different) although every write was accepted. Three picture burns on blank CD-Rs of one batch (FORNET) were written in full and read back identical after careful re-reads; no photo of them is recorded. Discs of that batch come in two kinds of spiral that alternate on the spindle, so a turn table taken from the other kind winds the spokes up. No result has been looked at under a microscope. These have not run on a real drive: placing the picture (`--scale`, `--offset-x-mm`, `--offset-y-mm`, `--rotate`, `--fit ring|disc`), the art band between two radii (`--art-inner-radius-mm`, `--art-outer-radius-mm`, which also ends the image early), the title ring with the title and date in large letters at the outer edge (`--title-ring`, DVD), the experimental audio CD picture hidden in the pre-gap before track 1 (`--pregap-art`; some players and rippers can play it as noise), the two-session burn of a picture with the files at the outer edge (`--files-outer`, then `disc-art burn` on a blank DVD-R or DVD+R: the picture session left open, the files laid out again for the drive's next writable address) and the Disc Art page: they were checked on generated images and on the simulated drive only, so where the picture lands on a real disc, and whether a burn stopped at the band's edge reads back normally, has not been seen.
The same holds for "Fill empty space with a picture" on the Data Disc and DVD-Video screens (`burn-data --fill-picture <file.png>`, `burn-dvd --fill-picture <file.png>|auto`; off by default): the files stay on the inner part of a single-layer DVD or BD and a picture is drawn on the rest, so the whole disc is written (a longer burn) and it is closed; appended or open burns refuse the option. `auto` on a DVD-Video takes one frame of the main movie with FFmpeg, and burns without the picture, saying so, when FFmpeg is not installed. In the simulator a filled DVD-R of each kind was read back with every file identical and no picture sector inside the file system.
Audio CDs have the same option, also off by default and also tested only in the simulator ("Fill empty space with a picture" on the Audio CD screen, `burn-audio --native --fill-picture <picture>|auto`): the music session is written as before, then a second session holds a small ISO 9660 volume (`CDPLUS/INFO.CDP` and the picture in `PICTURES`) and Mode 1 data sectors drawn as the picture to the end of the disc, which is then closed. CD players read only the first session, so the track list is the same and the picture is never played as sound. `auto` uses cover art embedded in the music files, else `cover.jpg` / `folder.jpg` next to them, else, only when the online lookup is allowed (`--lookup`, or "Look up the cover online"), the Cover Art Archive front cover of the album found on MusicBrainz by its title and artist; with no picture the disc is burned without it, and the result says so. In the simulator the music session passed `verify --cue`, the track list matched a burn without the picture, and the picture read back from the disc.
`--test-write` and
`--test-first` work as for audio (DVD+R has no test write). On real hardware the DVD paths have run on one drive so far (the LG GP60NB50); audio CDs have run on two (the GP60NB50 and the Lite-On iHAS124). A second DVD writer (Lite-On iHAS124) has been probed read-only (profiles, write speeds, tray load) and has burned one data CD-R with direct drive commands (206 MB, 497 files, read back and every file identical, 2026-11-20) and one audio CD-R with CD-Text (2026-11-30, above); the same data through Windows' writer on a second CD-R took 338 s against 126 s. On 2026-11-21 it was also probed read-only with a blank DVD-R, DVD+R, DVD-RW and CD-RW: it offers 16x, 12x, 8x and 6x on the DVD-R and DVD+R, 2x on the DVD-RW and 10x on the CD-RW, is ready 10 to 18 s after `load`, and each blank disc reads as one sector. No DVD has been written on it. A third writer, an LG BP50NB40 (USB Blu-ray writer), was connected and probed read-only on 2026-11-26 (BD-RE, BD-R and M-DISC BD-R, where the M-DISC BD-R media ID read byte-for-byte the same as a plain Verbatim BD-R) and has burned single-layer BD-RE discs with both the direct writer and Windows' writer, and one single-layer BD-R SRM with the direct writer (above); no CD, DVD or multi-layer Blu-ray disc has been written on it yet.

Examples:

```powershell
ignisdisc-cli drives
ignisdisc-cli build-iso --input "C:\Photos\2026" --output C:\temp\photos.iso --label PHOTOS_2026
ignisdisc-cli burn-iso --drive D: --iso C:\Images\ubuntu.iso --speed 8
ignisdisc-cli burn-data --drive D: --input "C:\Deploy" --label INSTALLER --boot-bios etfsboot.com --boot-uefi efisys.bin
ignisdisc-cli burn-audio --drive D: --tracks "01.wav,02.wav,03.wav" --title "Demo Album" --artist "Me" --dao
ignisdisc-cli rip --drive D: --output C:\Backup\disc.iso
ignisdisc-cli copy-disc --source D: --native
ignisdisc-cli rip-audio --drive D: --output C:\Music\Album --format flac --lookup --verify-accuraterip
ignisdisc-cli archive-stage --input "C:\Photos" --staging C:\temp\archive --media dvd --redundancy 10
ignisdisc-cli archive-burn --drive D: --disc C:\temp\archive\disc01 --native
ignisdisc-cli recover --drive D: --out C:\Rescued\disc01
ignisdisc-cli erase --drive D:
```

### Subtitles by speech recognition (optional)

IgnisDisc can make English (or other-language) subtitles for a movie that has none, with
[whisper.cpp](https://github.com/ggml-org/whisper.cpp) (MIT). It is not bundled: `install-subtitle-tool` or the
*Install subtitle tool (1-Click)* button on the DVD-Video screen downloads whisper.cpp 1.9.5 and its models into
`%LOCALAPPDATA%\Programs\whisper.cpp`, each file checked against a SHA-256 pinned in IgnisDisc. The build is picked
from the display adapters Windows lists: NVIDIA with driver 551.61 or newer gets the CUDA build and the large-v3-turbo
model (2.3 GB). With no NVIDIA GPU but an AMD or Intel one, integrated graphics included, it gets a Vulkan build of
the same whisper.cpp 1.9.5 source and the large-v3-turbo model (1.6 GB). whisper.cpp publishes no Windows GPU build for
AMD or Intel, so [a workflow in this repository](.github/workflows/whisper-vulkan.yml) builds it from the official
tagged source on a GitHub-hosted runner, records a build provenance attestation
(`gh attestation verify <zip> -R tether-works/IgnisDisc`), and attaches it to the `whisper-vulkan-1.9.5` pre-release.
It needs a graphics driver with Vulkan support; without one, whisper.cpp falls back to the processor and IgnisDisc
says so. Any other PC runs on the processor with the base model (160 MB).

```powershell
ignisdisc-cli install-subtitle-tool --plan-only          # what would be downloaded for this PC, and why
ignisdisc-cli install-subtitle-tool
ignisdisc-cli generate-subtitles --input "D:\Movies\Film.mp4" --output "D:\Movies\Film.srt"
ignisdisc-cli burn-dvd --drive E: --video-ts "D:\Movies\Film.mp4" --generate-subtitles
```

FFmpeg extracts the first audio track, whisper.cpp writes the subtitles with voice activity detection (so music and
silence are skipped instead of filled with invented lines), and long or repeated lines are tidied. The result is kept in
`%LOCALAPPDATA%\IgnisDisc\SubtitleCache`, never next to the movie, and reused while the movie file is unchanged.
`burn-dvd` only generates subtitles for movies with no `.srt` beside them, and puts them on the disc as its subtitle
track with a "Play with subtitles" menu button (authored end to end from a 5-minute excerpt on the test PC). A full-length film with
generated subtitles was burned to a worn DVD+RW on one drive (LG GP60NB50, 2026-11-14), but the read-back check of
that disc failed; no disc with generated subtitles has been played in a stand-alone player yet. Muxing the subtitle track needs a recent FFmpeg, such as the 1-click
download: a 2021 build crashed on it.

Measured on one PC, on an 86-minute animated feature, against its human-made subtitles:

| Hardware | Model | Movie to `.srt` | Word error rate |
| --- | --- | ---: | ---: |
| NVIDIA RTX 3090 | large-v3-turbo | 3.3 min (26x real time) | 24.9% |
| 16-core desktop processor, no GPU | base | 3.4 min | 34.3% |
| Intel UHD Graphics 770 (integrated), Vulkan build | large-v3-turbo | 18.1 min\* (4.8x real time) | 26.0% |
| NVIDIA RTX 3090, Vulkan build | large-v3-turbo | 60 s\* | 26.1% |

\* Speech recognition alone, from the already extracted audio; the first two rows include reading the audio from the
movie file. On that same audio the CUDA build took 56 s. The Vulkan build has not been run on an AMD GPU yet.

The error rate also counts places where the human subtitles shorten the dialogue. Names suffer most: an invented place
name was never heard right. The large model on that processor ran at 1.7 times real time (178 s for 5 minutes of
audio, about 50 minutes for this film), so the better model needs a GPU; a laptop processor will be slower than the
figures above. Read the subtitles
before relying on them.

---

## Desktop app

Workspaces (10): Data Disc (including bootable discs and Save as ISO), Audio CD (burn, and rip with AccurateRip / secure
mode / read-offset detection), DVD-Video, Disc Image (burn/rip/verify `.iso` and `.bin/.cue`), Archive (plan, stage,
burn, verify and repair multi-disc archives), Drive Utilities (erase, scan, media inspector), Virtual Drive manager,
Disc Picture Calibration (Calibration), Disc Art, and Settings.
Projects save as `.cdbproj` JSON files.

---

## Building from source

Requirements: Windows 10 1903+ or Windows 11, x64, and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet build CdBurner.sln -c Release
dotnet test  CdBurner.sln -c Release
```

The `Core` test project also runs on Linux/macOS (`-p:EnableWindowsTargeting=true`); hardware and WPF tests need Windows.

Build the installer and portable zip:

```powershell
pwsh scripts/Build-Installer.ps1
# optionally bundle ffmpeg (an LGPL build is recommended) together with its license:
pwsh scripts/Build-Installer.ps1 -FfmpegPath C:\tools\ffmpeg\bin\ffmpeg.exe -FfmpegLicensePath C:\tools\ffmpeg\LICENSE.txt
```

### Project layout

| Project | Contents |
| --- | --- |
| `src/CdBurner.Core` | File system builder (ISO 9660 / Joliet / UDF / El Torito), audio, CUE, DVD-Video, persistence, services |
| `src/CdBurner.Hardware` | IMAPIv2 COM interop, SCSI pass-through, physical sector reader, virtual drive simulator |
| `src/CdBurner.Lithography` | Picture-disc encoding, Rosetta hybrid disc builder, and optical calibration solvers |
| `src/CdBurner.Cli` | `ignisdisc-cli` / `cdburner-cli` |
| `src/CdBurner.App` | WPF desktop app (`IgnisDisc.exe`) |
| `tools/CdBurner.Setup` | Per-user installer / uninstaller (`Uninstall-IgnisDisc.exe`) |
| `tools/CdBurner.SetupBootstrapper` | `.NET Framework 4.8` self-extracting installer bootstrapper (`IgnisDisc-Setup.exe`) |
| `tests/*` | xUnit tests (virtual drive, image validation with an independent reader, CLI and view-model tests) |

---

## Roadmap

- Direct drive-command writing tried on real dual-layer DVD-R, M-DISC BD-R and multi-layer Blu-ray discs (CD-R, CD-RW, DVD-R, DVD-RW, DVD+R, DVD+RW, dual-layer DVD+R, single-layer BD-RE and single-layer BD-R have run on real discs; DVD-RAM stays simulator-only because the medium is out of production)
- More drive models and stand-alone CD player checks (CD-Text has been checked in a car CD player; still open: ISRC and catalog codes, pre-emphasis, gap countdown, hidden audio before track 1, CD-Extra and Audio CD PAR2 recovery sessions on real discs)
- M-DISC BD-R and multi-layer Blu-ray burning, tested on real drives (single-layer BD-RE and BD-R SRM have run on one drive)
- Picture discs (`disc-art` on DVD-R/DVD+R, calibrated real pictures, placement and fill options) and the Rosetta hybrid DVD-R burned and read back on a real disc
- CUETools Database (CTDB) parity repair on more damaged discs and other drives (one CD with real read errors has been repaired)

---

## Code signing policy

Free code signing on Windows is provided by [SignPath.io](https://signpath.io), certificate by the
[SignPath Foundation](https://signpath.org) (application and CI pipeline configured; current release binaries are
unsigned until certificate provisioning completes).

- **Committers, reviewers, and approvers:** [tether-works](https://github.com/tether-works) maintainers. External pull
  requests require maintainer review before merge, and release builds are produced exclusively from tagged commits by
  `.github/workflows/release.yml` on GitHub-hosted runners.
- **Privacy policy:** No telemetry, and nothing is sent while the program is idle. Ripping an audio CD in the app looks
  the disc up in MusicBrainz, AccurateRip and the CUETools Database (CTDB) by default; each lookup can be switched off
  in the rip options or in Settings. Upgrading from a version before 1.20 switches the CTDB check on once. Update checks
  and tool downloads (FFmpeg, par2, subtitle tool) happen only when you ask for them. [SECURITY.md](SECURITY.md) lists
  every address contacted and what is sent.

---

## License

`GPL-3.0-or-later` — see [LICENSE](LICENSE), [TRADEMARKS.md](TRADEMARKS.md), and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

The source code in this repository is licensed under the GNU General Public License v3.0 or later. Pursuant to Section 7(e) of the GPLv3, the names **"IgnisDisc"**, **"tetherworks"**, **"Tetherworks"**, and the IgnisDisc application icons/logos are trademarks of Tetherworks. You may not distribute modified or unmodified binaries under the name **"IgnisDisc"** without prior written permission.
