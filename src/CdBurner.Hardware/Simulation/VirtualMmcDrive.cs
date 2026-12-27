using System.Buffers.Binary;
using CdBurner.Core.Abstractions;
using CdBurner.Core.Utilities;
using CdBurner.Hardware.NativeWriting;
using CdBurner.Hardware.Scsi;

namespace CdBurner.Hardware.Simulation;

public enum SimulatedC2Mode
{
    Mode294,
    Mode296Header,
    Mode296PioneerFooter
}

/// <summary>
/// A CD recorder at the SCSI command level, for testing the native writer without hardware. It answers the MMC
/// commands a Session-at-Once audio write uses and enforces what a real drive enforces: write parameters before the
/// cue sheet, cue sheet before WRITE, every WRITE at the next address with the right block size (96 bytes in a
/// CD-Text lead-in, 2,352 in the program area), nothing past the lead-out. Faults can be switched on to test the
/// writer's error handling. A test write leaves the disc blank, as on a real drive. A real write leaves a recorded
/// disc that answers READ TOC, CD-Text read-back and READ CD, shifted by a drive offset the way real hardware shifts
/// audio, so the read-back check is tested against the same behaviour. With a DVD profile it also answers the data
/// writer's DVD commands (RESERVE TRACK, SET STREAMING, CLOSE TRACK / SESSION / finalize) with the rules from libburn's
/// cookbook: whole 32 KiB blocks per WRITE, a reservation before Disc-At-Once, no mode page for DVD+R.
/// </summary>
public sealed class VirtualMmcDrive : IScsiTransport
{
    public const int MaxTransferBytes = 65536;

    private byte[] _modePage05 = CreateDefaultModePage05();
    private byte[] _modePage01 = CreateDefaultModePage01();
    private CueSheetState? _cue;
    private int _nextLba;
    private int _writesSinceBufferFull;
    private bool _unitAttention628Pending;

    // ---- Disc and drive description ----

    public string InquiryVendorId { get; set; } = "IGNIS";
    public string InquiryProductId { get; set; } = "VIRTUAL DVD/CD-RW";
    public string InquiryProductRevision { get; set; } = "1.00";

    public bool RejectsQualityScanF3 { get; set; }
    public bool RejectsQualityScanDf { get; set; }
    public int? QualityScanStepSectors { get; set; }
    public int? QualityScanErrorAtLba { get; set; }
    public int? QualityScanWin32ErrorAtPoll { get; set; }
    public int QualityScanStalePollsRemaining { get; set; }
    public int QualityScanStopCommandCount { get; private set; }
    public int QualityScanTeardownReadyCount { get; private set; }

    private int _qualityScanCursorLba;
    private int _qualityScanPollCount;
    private bool _qualityScanDfArmed;
    private bool _qualityScanHadActivity;
    private int _latchedDfC1;
    private int _latchedDfC2;
    private int _latchedDfCu;

    public bool MediaPresent { get; set; } = true;

    /// <summary>Removable Medium feature (0x0003) loading mechanism: 0 caddy, 1 tray (the default, as the GP60NB50), 2 pop-up.</summary>
    public byte LoadingMechanism { get; set; } = 1;

    /// <summary>The drive can close its tray (Load bit). Off by default, as the GP60NB50 reports: a spring tray.</summary>
    public bool CanLoadTray { get; set; }

    /// <summary>
    /// A disc lies in the tray, so a load leaves the drive with a medium. False: an empty tray, after which the drive
    /// answers 2/3A/00 (medium not present), as a real drive does.
    /// </summary>
    public bool DiscInTray { get; set; } = true;

    /// <summary>START STOP UNIT ejects (LoEj=1, Start=0) and loads (LoEj=1, Start=1) the drive accepted.</summary>
    public int TrayEjects { get; private set; }

    /// <inheritdoc cref="TrayEjects"/>
    public int TrayLoads { get; private set; }
    public ushort Profile { get; set; } = NativeSaoAudioWriter.ProfileCdR;

    /// <summary>Disc status from READ DISC INFORMATION: 0 blank, 1 appendable, 2 complete.</summary>
    public int DiscStatus { get; set; }

    public Msf LeadInStart { get; set; } = new(97, 34, 23);
    public Msf LastLeadOutStart { get; set; } = new(79, 59, 74);

    /// <summary>
    /// CD-R: how many sectors past the ATIP lead-out (<see cref="LastLeadOutStart"/>) this drive will record. Real drives
    /// differ widely: many refuse any cue sheet past the ATIP, a few take a few minutes. 0 (the default) refuses it.
    /// </summary>
    public int OverburnLimitSectors { get; set; }

    public bool OffersSessionAtOnce { get; set; } = true;

    /// <summary>CD: the drive lists Track at Once (feature 0x002D). Off for a drive that writes CDs only Session-at-Once.</summary>
    public bool OffersTrackAtOnce { get; set; } = true;

    public bool OffersTestWrite { get; set; } = true;
    public bool OffersRwSubchannel { get; set; } = true;
    public bool OffersBufferUnderrunFree { get; set; } = true;

    /// <summary>DVD-R/-RW: the drive offers incremental writing (feature 0x0021).</summary>
    public bool OffersIncremental { get; set; } = true;

    /// <summary>Capacity in sectors for discs whose addresses go past CD MSF times (DVD); null uses <see cref="LastLeadOutStart"/>.</summary>
    public int? CapacitySectors { get; set; }

    private int Capacity => CapacitySectors ?? LastLeadOutStart.ToLba();

    /// <summary>True for every DVD profile.</summary>
    public bool IsDvd => NativeTaoDataWriter.IsDvdProfile(Profile);

    private bool IsDvdPlusR => Profile is NativeTaoDataWriter.ProfileDvdPlusR or NativeTaoDataWriter.ProfileDvdPlusRDualLayer;

    /// <summary>True for every Blu-ray profile (40h–43h).</summary>
    public bool IsBluRay => NativeTaoDataWriter.IsBluRayProfile(Profile);

    private bool IsBdR => Profile == NativeTaoDataWriter.ProfileBdR;

    // ---- DVD+R DL layer break ----

    /// <summary>DVD+R DL: layer 0 capacity in sectors; null means half of <see cref="CapacitySectors"/>.</summary>
    public int? Layer0CapacitySectors { get; set; }

    /// <summary>DVD+R DL: the layer break is fixed already (READ DISC STRUCTURE 20h byte 4 bit 7) and cannot be sent.</summary>
    public bool LayerBreakFixed { get; set; }

    /// <summary>SEND DISC STRUCTURE 20h fails with 5/26/00.</summary>
    public bool RejectsLayerBreak { get; set; }

    // ---- DVD Book Type bitsetting ----

    private DvdBookType? _dvdBookType;

    /// <summary>Current DVD Book Type reported by READ DISC STRUCTURE (0xAD) format 0x00 and vendor queries.</summary>
    public DvdBookType DvdBookType
    {
        get => _dvdBookType ?? DefaultBookTypeForProfile(Profile);
        set => _dvdBookType = value;
    }

    /// <summary>Physical Format Information Part Version nibble (lower 4 bits of byte 4 in format 0x00).</summary>
    public byte DvdPartVersion { get; set; } = 0x01;

    /// <summary>When true, standard MMC SEND DISC STRUCTURE (0xBF) format 0x00 fails with 5/24/00 (as on most real drives).</summary>
    public bool RejectsMmcBookType { get; set; }

    /// <summary>When true, vendor bitsetting opcodes (0xDF 0x0F, 0xFA, 0xFC) fail with 5/20/00.</summary>
    public bool RejectsVendorBookType { get; set; }

    /// <summary>Overrides whether Lite-On/MediaTek 0xDF 0x0F bitsetting is handled; null infers from INQUIRY identity.</summary>
    public bool? SupportsLiteOnBookType { get; set; }

    /// <summary>Overrides whether LG/HL-DT-ST 0xFA/0xFC bitsetting is handled; null infers from INQUIRY identity.</summary>
    public bool? SupportsLgBookType { get; set; }

    /// <summary>With <see cref="RejectsLayerBreak"/>: the drive sets the break anyway, as reported on the cdwrite list.</summary>
    public bool SetsLayerBreakDespiteError { get; set; }

    /// <summary>The layer 0 size received with SEND DISC STRUCTURE 20h; null when none was sent.</summary>
    public int? LayerBreakSent { get; private set; }

    private bool IsDvdPlusRDualLayer => Profile == NativeTaoDataWriter.ProfileDvdPlusRDualLayer;

    // ---- DVD-R DL layer jump ----

    /// <summary>
    /// The drive offers Layer Jump Recording (feature 0x0033, current with a DVD-R DL in the drive). On by default: the
    /// GP60NB50 lists it. False makes a drive without the feature, which reports no 0x0033 descriptor at all.
    /// </summary>
    public bool OffersLayerJump { get; set; } = true;

    /// <summary>SEND DISC STRUCTURE 23h fails with 5/26/00 and the jump address is not taken.</summary>
    public bool RejectsLayerJump { get; set; }

    /// <summary>The manual layer jump address received with SEND DISC STRUCTURE 23h; null when none was sent.</summary>
    public int? LayerJumpAddressSent { get; private set; }

    /// <summary>Every WRITE (10) on a DVD-R DL as (LBA, sectors), to check where the host wrote after the jump.</summary>
    public List<(int Lba, int Sectors)> DvdWrites { get; } = new();

    private bool IsDvdMinusRDualLayer => Profile is NativeTaoDataWriter.ProfileDvdMinusRDualLayer or NativeTaoDataWriter.ProfileDvdMinusRDualLayerJump;

    private bool LayerJumpModeSet => IsDvdMinusRDualLayer && _dvdModeSet && (_modePage05[2] & 0x0F) == WriteParametersPage.WriteTypeLayerJump;

    private int? _layerJumpAddress; // last layer 0 LBA before the jump, as set with format 23h
    private int _layer0Written;     // sectors written on layer 0 once the jump has been made; 0 before
    private int _closedLayer0Sectors; // the same, kept from SYNCHRONIZE CACHE until the session is closed

    private int Layer0Capacity => Layer0CapacitySectors ?? Capacity / 2;

    /// <summary>DVD+R and BD-R: written in sequence with no mode page, then CLOSE TRACK and close or finalize.</summary>
    private bool IsPlusRLike => IsDvdPlusR || IsBdR;

    /// <summary>DVD and Blu-ray discs share the data-disc write, flush and close handling here.</summary>
    private bool WritesLikeDvd => IsDvd || IsBluRay;

    /// <summary>Blu-ray: the drive offers BD writing (feature 0x0041). False makes it a drive that only reads Blu-ray.</summary>
    public bool OffersBdWrite { get; set; } = true;

    /// <summary>BD-RE: false makes it a new, unformatted disc that refuses writes until FORMAT UNIT type 00h.</summary>
    public bool BdReFormatted { get; set; } = true;

    /// <summary>
    /// BD-RE, as the LG BP50NB40 answers a new disc (2026-11-26): while <see cref="BdReFormatted"/> is false, GET
    /// CONFIGURATION lists BD Write (0x0041) but not as current, and READ CAPACITY fails with 3/31/00 (medium format
    /// corrupted). Once FORMAT UNIT has run the feature is current again.
    /// </summary>
    public bool BdWriteNotCurrentUntilFormatted { get; set; }

    /// <summary>
    /// BD-RE and DVD-RAM: a WRITE (12) with the Streaming bit that does not start and end on a whole error-correction
    /// block (32 sectors on Blu-ray, 16 on DVD-RAM) fails with 5/24/00, as the LG BP50NB40 did. On by default.
    /// </summary>
    public bool RejectsPartialBlockStreamingWrite { get; set; } = true;

    /// <summary>BD-RE: BD Write (0x0041) stays listed but not current even after formatting (a drive that will not write it).</summary>
    public bool BdWriteStaysNotCurrent { get; set; }

    /// <summary>
    /// BD-RE: the type-dependent parameters FORMAT UNIT type 00h is accepted with; any other answers 5/26/00. The default
    /// is libburn's block length 0x000800. Which one the BP50NB40 takes is settled on its first real format.
    /// </summary>
    public int[] AcceptedBdReDefaultTypeParameters { get; set; } = { 0x000800 };

    /// <summary>
    /// The READ FORMAT CAPACITIES reply the LG BP50NB40 gave for a new CMC Magnetics BD-RE (CMCMAG-CN2), byte for byte
    /// (2026-11-26): current/maximum 12,219,392 blocks, unformatted, block length 20,480; then 00h 11,826,176 / 0x003000,
    /// 01h 11,564,032 / 0x000800, 30h 11,826,176 / 0x003000, 30h 11,564,032 / 0x005000, 30h 12,088,320 / 0x001000 and
    /// 31h 12,219,392 / 0x000800.
    /// </summary>
    public static byte[] Bp50nb40NewBdReFormatCapacities() => Convert.FromHexString(
        "00000038" + "00BA7400" + "01005000" +
        "00B47400" + "00003000" +
        "00B07400" + "04000800" +
        "00B47400" + "C0003000" +
        "00B07400" + "C0005000" +
        "00B87400" + "C0001000" +
        "00BA7400" + "C4000800");

    private bool BdWriteCurrent => IsBluRay && OffersBdWrite && Profile != NativeTaoDataWriter.ProfileBdRom && !BdWriteStaysNotCurrent &&
        !(BdWriteNotCurrentUntilFormatted && Profile == NativeTaoDataWriter.ProfileBdRe && !BdReFormatted);

    /// <summary>
    /// Blu-ray: layers the disc has, as READ DISC STRUCTURE format 00h reports them in each DI unit's byte 3. A multi-layer
    /// disc keeps profile 41h (BD-R) or 43h (BD-RE); only this and the capacity tell it apart from a single-layer one.
    /// </summary>
    public int BdLayerCount { get; set; } = 1;

    /// <summary>Blu-ray: READ DISC STRUCTURE format 00h fails with 5/24/00, like a drive that does not give the BD Disc Information.</summary>
    public bool RejectsBdDiscInformation { get; set; }

    /// <summary>BD-R: false makes a new disc that READ FORMAT CAPACITIES reports as unformatted; FORMAT UNIT sets it true.</summary>
    public bool BdRFormatted { get; private set; }

    /// <summary>
    /// BD-R: the format types READ FORMAT CAPACITIES offers a blank, unformatted disc as (type, blocks, type-dependent
    /// parameter), for example 00h with the whole capacity and 32h with less for the spare areas. Null: READ FORMAT
    /// CAPACITIES answers from <see cref="FormatCapacitiesResponse"/> only.
    /// </summary>
    public (byte Type, int Blocks, int TypeParameter)[]? BdRFormatOffers { get; set; }

    /// <summary>Every WRITE (10) a BD-R accepted as (LBA, sectors), to check each one is whole 64 KiB clusters.</summary>
    public List<(int Lba, int Sectors)> BdWrites { get; } = new();

    /// <summary>The format type of the last FORMAT UNIT a Blu-ray disc accepted; null when none was.</summary>
    public byte? LastBdFormatType { get; private set; }

    /// <summary>Refuse WRITE (12) (0xAA) with 5/20/00 (Invalid Command Operation Code).</summary>
    public bool RejectsWrite12 { get; set; }

    /// <summary>Total WRITE (12) commands received by this virtual drive.</summary>
    public int Write12CommandCount { get; private set; }

    /// <summary>Total WRITE (12) commands with the MMC-5 Streaming bit (0x80 in byte 10) set.</summary>
    public int StreamingWrite12CommandCount { get; private set; }

    /// <summary>Every WRITE (12) received: start LBA, block count, and Streaming bit state.</summary>
    public List<(int Lba, int Count, bool Streaming)> Write12Log { get; } = new();

    // ---- Faults ----

    /// <summary>TEST UNIT READY answers 2/04/01 (becoming ready) this many times first.</summary>
    public int NotReadyResponses { get; set; }

    /// <summary>
    /// How long the drive holds the first WRITE of a recording while it calibrates the laser. A timeout given to that
    /// WRITE shorter than this fails it as Windows does (Win32 error 121, nothing recorded), as the GP60NB50 did on a
    /// blank DVD+R DL with a 60 s timeout (2026-11-14). Null: no calibration delay.
    /// </summary>
    public TimeSpan? FirstWriteCalibration { get; set; }

    /// <summary>The timeout the host gave each WRITE, in order.</summary>
    public List<TimeSpan> WriteTimeouts { get; } = new();

    /// <summary>
    /// How long each WRITE takes, as a real drive does once its buffer is full (the Lite-On iHAS124 took 22.4 ms per
    /// 27-sector audio WRITE at 16x, 2026-11-30). Zero (the default): writes return at once, so the host is never
    /// ahead of the drive and a host read-ahead stays near empty.
    /// </summary>
    public TimeSpan WriteDelay { get; set; }

    /// <summary>MODE SELECT stores the page with the Test Write bit cleared, so the read-back shows it off.</summary>
    public bool DropsTestWriteBit { get; set; }

    /// <summary>The page reads back with Test Write set, but the drive records the disc anyway.</summary>
    public bool RecordsDuringTestWrite { get; set; }

    /// <summary>MODE SELECT with data block type 3 fails with 5/26/00.</summary>
    public bool RejectsDataBlockType3 { get; set; }

    /// <summary>
    /// Puts the drive's write parameters page in the state a DVD-R Disc-At-Once burn leaves behind (write type 2, track
    /// mode 5, data block type 8). A real drive keeps the page across a disc change, so the next burn starts from it.
    /// </summary>
    public void LeaveDvdDiscAtOnceWriteParameters()
    {
        _modePage05 = WriteParametersPage.FromPageBytes(_modePage05)
            .ForDvdDiscAtOnce(testWrite: false, bufferUnderrunFree: true).Bytes.ToArray();
    }

    /// <summary>A CD-Text lead-in cue entry with a time other than 00:00:00 fails with 5/26/00.</summary>
    public bool RejectsLeadInTimeInCueSheet { get; set; }

    /// <summary>An XA lead-in cue entry with data form 0x24 fails with 5/26/00, forcing fallback to 0x01.</summary>
    public bool RejectsXaLeadInDataForm { get; set; }

    /// <summary>WRITE covering this LBA fails with 3/0C/00 (write error).</summary>
    public int? WriteErrorAtLba { get; set; }

    /// <summary>Every Nth WRITE first answers 2/04/08 (long write in progress) once.</summary>
    public int BufferFullEveryNWrites { get; set; }

    /// <summary>
    /// After a test write, READ DISC INFORMATION shows the simulated session as open (status 1) until
    /// <see cref="Reload"/>, as the LG GP60NB50 does. Off: the disc reads as blank straight away.
    /// </summary>
    public bool ShowsSimulatedSessionAfterTestWrite { get; set; } = true;

    /// <summary>A recorded Session-at-Once disc written with multi-session 00b is closed (status 2). Off: it reads as
    /// an open session (status 1). With multi-session 11b the disc is always left open, as the field asks.</summary>
    public bool ClosesDiscAfterWrite { get; set; } = true;

    /// <summary>The drive accepts multi-session 11b in mode page 05h but closes a Session-at-Once disc anyway (status 2,
    /// no B0h pointer), to test that the writer notices.</summary>
    public bool IgnoresMultiSessionField { get; set; }

    /// <summary>Keep the bytes sent with WRITE so tests can inspect them and a recorded disc can be read back.</summary>
    public bool CaptureWrites { get; set; } = true;

    /// <summary>
    /// Audio reads back this many samples later than it was written (the combined write and read offset every real
    /// drive has). Samples shifted in from outside the recorded area read as silence.
    /// </summary>
    public int ReadOffsetSamples { get; set; }

    /// <summary>
    /// Audio lands this many samples later than it was sent (the drive's write offset; negative = earlier). Reads see
    /// the disc as written, so the shift measured on read-back is write offset + read offset, as on a real drive.
    /// </summary>
    public int WriteOffsetSamples { get; set; }

    /// <summary>READ CD returns this sector with one sample changed, like a marginal burn.</summary>
    public int? ReadBackDifferenceAtLba { get; set; }

    /// <summary>Additional sectors whose read-back differs by one byte without failing.</summary>
    public HashSet<int> ReadBackDifferenceLbas { get; } = new();

    /// <summary>READ CD of this sector fails with 3/11/00 (unrecovered read error).</summary>
    public int? ReadErrorAtLba { get; set; }

    /// <summary>Additional sectors that fail read-back with 3/11/00.</summary>
    public HashSet<int> ReadErrorLbas { get; } = new();

    /// <summary>
    /// Data-disc sectors that read with a passing fault, like a tracking or focus upset: a READ (10) that covers one
    /// fails with 3/11/00 while its count is above zero, and each such failed command lowers the count by one. At
    /// zero the sector reads normally.
    /// </summary>
    public Dictionary<int, int> TransientReadErrorLbas { get; } = new();

    /// <summary>
    /// Raw 2,352-byte corrupted CD sectors keyed by LBA. Cooked READ(10) always fails with 3/11/00 on these LBAs,
    /// while raw READ CD returns the stored 2,352-byte frame only when Mode Page 0x01 enables TB=1 and DCR=1.
    /// </summary>
    public Dictionary<int, byte[]> CorruptedRawSectors { get; } = new();

    /// <summary>Refuse MODE SENSE(10) / MODE SELECT(10) for Mode Page 0x01 with 5/24/00.</summary>
    public bool RejectsModePage01 { get; set; }

    /// <summary>Refuse MODE SELECT(10) on Mode Page 0x01 when TB or DCR is set (5/26/00).</summary>
    public bool RejectsRawErrorRecoveryBits { get; set; }

    /// <summary>Fail SYNCHRONIZE CACHE with a write/flush error.</summary>
    public bool RejectsSynchronizeCache { get; set; }

    /// <summary>Shift the recorded data track's start LBA and shorten lead-out in READ TOC format 0.</summary>
    public bool WrongDataToc { get; set; }

    /// <summary>
    /// Sectors written correctly but hard to read, like the outer edge of a weak CD-R on the GP60NB50: the first
    /// <see cref="MarginalBadReads"/> reads of each return one sample changed (the drive's interpolation) with GOOD
    /// status, and with C2 error bits set when C2 pointers were asked for; later reads return the right audio.
    /// </summary>
    public HashSet<int> MarginalLbas { get; } = new();

    /// <summary>How many reads of a <see cref="MarginalLbas"/> sector come back wrong; <see cref="int.MaxValue"/> = never clean.</summary>
    public int MarginalBadReads { get; set; } = 2;

    /// <summary>READ CD asking for C2 error pointers is refused with 5/24/00, like a drive without them.</summary>
    public bool RejectsC2Pointers { get; set; }

    /// <summary>C2 error pointer format returned by READ CD: 294-byte bitmap, 296-byte MMC header+bitmap, or 296-byte Pioneer bitmap+footer.</summary>
    public SimulatedC2Mode C2Mode { get; set; } = SimulatedC2Mode.Mode294;

    /// <summary>READ CD commands that asked for C2 error pointers.</summary>
    public int C2ReadCommands { get; private set; }

    /// <summary>
    /// Like the Lite-On iHAS124 (SATA, firmware CL9E, 2026-12-07): the drive accepts both C2 layouts, but a READ CD
    /// with the 294-byte layout for more than one sector fails with 3/11/05 (after about 7 s on the real drive) unless
    /// every sector is still in the drive's read-ahead cache (<see cref="C2BurstReadAheadSectors"/> past the last
    /// successful READ CD). One-sector 294-byte reads and the 296-byte layout (<see cref="C2Mode"/>, Pioneer footer if
    /// <see cref="C2Mode"/> is <see cref="SimulatedC2Mode.Mode294"/>) work.
    /// </summary>
    public bool FailsMultiSector294C2Reads { get; set; }

    /// <summary>Sectors past the last successful READ CD that <see cref="FailsMultiSector294C2Reads"/> treats as cached.</summary>
    public int C2BurstReadAheadSectors { get; set; } = 64;

    /// <summary>Multi-sector 294-byte C2 reads refused because of <see cref="FailsMultiSector294C2Reads"/>.</summary>
    public int FailedMultiSector294C2Reads { get; private set; }

    private int _c2CacheStart = int.MinValue;
    private int _c2CacheEnd = int.MinValue;

    private readonly Dictionary<int, int> _marginalReads = new();

    /// <summary>The recorded disc returns no CD-Text although a CD-Text lead-in was sent.</summary>
    public bool LosesCdText { get; set; }

    /// <summary>The recorded table of contents places track 2 and later one sector late.</summary>
    public bool ShiftsTrackStartsInToc { get; set; }

    /// <summary>The drive ignores the pre-emphasis and copy-permitted bits of the cue sheet.</summary>
    public bool DropsControlBits { get; set; }

    /// <summary>SET CD SPEED fails with 5/24/00.</summary>
    public bool RejectsSetSpeed { get; set; }

    /// <summary>The recorded disc shows no catalog number and no ISRC codes (the drive dropped them while writing).</summary>
    public bool LosesCatalogAndIsrc { get; set; }

    /// <summary>The ISRC of this track reads back with its last character changed.</summary>
    public int? ChangesIsrcOfTrack { get; set; }

    /// <summary>The drive refuses READ SUB-CHANNEL (5/20/00), so the codes cannot be read back at all.</summary>
    public bool RejectsReadSubChannel { get; set; }

    /// <summary>READ CD asking for sub-channel data is refused with 5/24/00, forcing fallback to READ SUB-CHANNEL.</summary>
    public bool RejectsReadCdSubChannel { get; set; }

    /// <summary>READ CD Formatted Q encodes track, index, and MSF fields in BCD instead of binary.</summary>
    public bool ReturnsBcdInReadCdSubChannel { get; set; }

    /// <summary>LBAs where Q sub-channel reports ADR != 1 instead of position frames.</summary>
    public HashSet<int> NonPositionSubChannelLbas { get; } = new();

    /// <summary>READ CD commands that requested sub-channel data and succeeded.</summary>
    public int SubChannelReadCdCommands { get; private set; }

    private int _lastReadAudioLba;

    // ---- Read-timing simulation ----

    /// <summary>Optional CAV spiral/cache timing model for <c>READ CD</c> timing captures.</summary>
    public SimulatedDriveTimingModel? TimingModel { get; set; }

    /// <summary>Simulated high-resolution clock in microseconds, advanced by <see cref="TimingModel"/> on <c>READ CD</c>.</summary>
    public double SimulatedClockMicroseconds { get; private set; }

    private int _timingHeadLba;
    private int _timingCacheStart = -1;
    private int _timingCacheEnd = -1;
    private Random? _timingRandom;
    private SimulatedDriveTimingModel? _timingRandomOwner;

    // ---- Track-at-Once data writing ----

    /// <summary>READ TRACK INFORMATION fails with 5/20/00, as on drives that do not offer it.</summary>
    public bool RejectsReadTrackInformation { get; set; }

    /// <summary>
    /// READ TRACK INFORMATION of track number FFh (the invisible track) fails with 5/24/00 on DVD and Blu-ray media;
    /// the track has to be asked for by its number. On by default: the GP60NB50 answered so on an open DVD-R
    /// (2026-11-13) while it accepts FFh on CD-R and CD-RW.
    /// </summary>
    public bool RejectsInvisibleTrackShorthandOnDvd { get; set; } = true;

    /// <summary>READ TRACK INFORMATION of a blank disc reports this next writable address instead of 0.</summary>
    public int? NextWritableAddressOverride { get; set; }

    /// <summary>CLOSE TRACK/SESSION fails with 3/0C/00.</summary>
    public bool RejectsCloseSession { get; set; }

    /// <summary>With the Immed bit, TEST UNIT READY answers "not ready" this many times while the session is closed.</summary>
    public int CloseSessionBusyPolls { get; set; } = 3;

    /// <summary>The data track sent with WRITE (10) in Track-at-Once mode (2,048 bytes per sector).</summary>
    public MemoryStream DataTrackWritten { get; } = new();

    /// <summary>The last CLOSE TRACK/SESSION close function received.</summary>
    public byte? LastCloseFunction { get; private set; }

    private bool _taoArmed;        // MODE SELECT set Track-at-Once since the last track
    private int _taoNextLba;       // next writable address of the open track (0: nothing written to it yet)
    private int _taoStartLba;      // where the open track starts: 0 on a blank disc, the next session's address on an open one
    private int _taoClosedSectors; // sectors of a track flushed with SYNCHRONIZE CACHE, waiting for CLOSE SESSION
    private bool _taoTestWrite;

    // ---- Multi-session data discs ----

    /// <summary>One data session on the disc: its single track's start and length, and the lead-out the drive reports.
    /// <paramref name="DataMode"/> is 1 for Mode 1 sectors, 2 for CD-ROM XA Mode 2 Form 1 sectors (written with data block
    /// type 10); <paramref name="SessionFormat"/> is the disc type of its lead-in (00h CD-ROM, 20h CD-ROM XA), and
    /// <paramref name="SubHeader"/> the 4-byte sub-header the drive put in every Mode 2 sector.</summary>
    public sealed record DataSession(int TrackStartLba, int TrackSectors, int LeadOutLba, byte DataMode = 1, byte SessionFormat = 0x00,
        byte[]? SubHeader = null);

    private readonly List<DataSession> _dataSessions = new();
    private readonly List<(int StartLba, byte[] Data)> _laterSessionData = new();

    /// <summary>The data sessions on the disc, oldest first.</summary>
    public IReadOnlyList<DataSession> DataSessions => _dataSessions;

    // A Session-at-Once first session (audio, CD-Extra): its tracks come before any data session's, so the data
    // sessions are numbered from 2 and their tracks from the number after its last track. 0: no such session.
    private int _audioSessionTracks;
    private int _audioSessionLeadOutLba;

    private int SessionsBeforeData => _audioSessionTracks > 0 ? 1 : 0;

    /// <summary>
    /// While the disc is open for another session (disc status 1): the start of the invisible track, which READ TRACK
    /// INFORMATION reports as its next writable address. Null on a blank or closed disc.
    /// </summary>
    public int? NextSessionAddress { get; private set; }

    /// <summary>
    /// CD: the lead-out of the first session takes 6,750 sectors (1:30), of later ones 2,250 (0:30); the next session's
    /// lead-in 4,500 (1:00) and its first track's pre-gap 150 (0:02), so the next track starts 11,400 sectors after the
    /// first lead-out begins and 6,900 after later ones (Orange Book multi-session layout; cdrecord -msinfo gives the same).
    /// </summary>
    public const int CdFirstSessionGapSectors = 6_750 + 4_500 + 150;

    /// <inheritdoc cref="CdFirstSessionGapSectors"/>
    public const int CdLaterSessionGapSectors = 2_250 + 4_500 + 150;

    /// <summary>
    /// DVD-R on the GP60NB50: a first session is never shorter than this in the table of contents (a 36,032-sector
    /// track was reported with its lead-out at 65,264), and the second session starts
    /// <see cref="DvdFirstSessionGapSectors"/> later (93,952 there; and 131,152 after a 102,464-sector first track
    /// written by the Windows writer; measured 2026-11-11 and 2026-11-10). Every later session starts
    /// <see cref="DvdLaterSessionGapSectors"/> after the one before ends (four direct sessions at 0, 93,952, 115,520 and
    /// 137,040, 2026-11-13). Used for DVD-RW and DVD+R as well until they are measured.
    /// </summary>
    public const int DvdFirstSessionMinimumEndLba = 65_264;

    /// <inheritdoc cref="DvdFirstSessionMinimumEndLba"/>
    public const int DvdFirstSessionGapSectors = 28_688;

    /// <inheritdoc cref="DvdFirstSessionMinimumEndLba"/>
    public const int DvdLaterSessionGapSectors = 6_160;

    /// <summary>
    /// DVD+R on the GP60NB50: no minimum session length, and every next session starts 2,048 sectors after the last one
    /// ends (three direct sessions at 0, 17,472 and 34,928 after tracks of 15,424 and 15,408 sectors, 2026-11-13).
    /// </summary>
    public const int DvdPlusRSessionGapSectors = 2_048;

    /// <summary>
    /// Loads a disc that already holds data sessions (from a virtual disc): each one track of 2,048-byte sectors.
    /// <paramref name="nextSessionAddress"/> leaves the disc open with the next session starting there; null closes it.
    /// </summary>
    public void LoadDataSessions(IReadOnlyList<(int StartLba, byte[] Data)> sessions, int? nextSessionAddress)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        _dataSessions.Clear();
        _laterSessionData.Clear();
        _recordedTracks = new();
        _audioSessionTracks = 0;
        DataDiscImage = null;
        foreach (var (start, data) in sessions.OrderBy(s => s.StartLba))
        {
            int sectors = data.Length / 2048;
            StoreSessionData(start, data);
            _dataSessions.Add(new DataSession(start, sectors, start + sectors));
            _recordedTracks.Add(((byte)_dataSessions.Count, start, 0x40));
        }
        Recorded = _dataSessions.Count > 0;
        RecordedLeadOutLba = _dataSessions.Count > 0 ? _dataSessions[^1].LeadOutLba : 0;
        NextSessionAddress = Recorded ? nextSessionAddress : null;
        DiscStatus = !Recorded ? 0 : nextSessionAddress.HasValue ? 1 : 2;
    }

    /// <summary>
    /// Loads a disc holding an initial Session-at-Once audio session so a later data session can be appended at
    /// <paramref name="nextSessionAddress"/> (Enhanced CD / CD-Extra).
    /// </summary>
    public void LoadOpenAudioSession(
        IReadOnlyList<(byte TrackNumber, int Index01Lba, byte CueControl)> tracks,
        int leadOutLba,
        int? nextSessionAddress)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (tracks.Count == 0)
        {
            throw new ArgumentException("At least one audio track is required.", nameof(tracks));
        }

        _dataSessions.Clear();
        _laterSessionData.Clear();
        _recordedTracks = tracks.ToList();
        DataDiscImage = null;
        _audioSessionTracks = tracks.Count;
        _audioSessionLeadOutLba = leadOutLba;
        Recorded = true;
        RecordedLeadOutLba = leadOutLba;
        NextSessionAddress = nextSessionAddress;
        DiscStatus = nextSessionAddress.HasValue ? 1 : 2;
    }

    /// <summary>
    /// Appends already-recorded 2,048-byte data sessions after an initial audio session loaded by <see cref="LoadOpenAudioSession"/>.
    /// </summary>
    public void LoadAppendedDataSessions(IReadOnlyList<(int StartLba, byte[] Data)> sessions, int? nextSessionAddress)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        foreach (var (start, data) in sessions.OrderBy(s => s.StartLba))
        {
            int sectors = data.Length / 2048;
            StoreSessionData(start, data);
            _dataSessions.Add(new DataSession(start, sectors, start + sectors));
            _recordedTracks.Add(((byte)(_audioSessionTracks + _dataSessions.Count), start, 0x40));
            RecordedLeadOutLba = start + sectors;
        }
        Recorded = _audioSessionTracks > 0 || _dataSessions.Count > 0;
        NextSessionAddress = nextSessionAddress;
        DiscStatus = nextSessionAddress.HasValue ? 1 : 2;
    }

    /// <summary>The recorded user data of one session, as the drive would read it.</summary>
    public byte[] ReadSessionData(DataSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        byte[] data = new byte[checked((int)(session.TrackSectors * 2048L))];
        if (TryFindRecorded(session.TrackStartLba, session.TrackSectors, out byte[]? source, out int offset))
        {
            source.AsSpan(offset, data.Length).CopyTo(data);
        }
        return data;
    }

    /// <summary>The sessions' data: the first from LBA 0 in <see cref="DataDiscImage"/>, later ones kept apart (the gaps
    /// between sessions hold nothing and cannot be read).</summary>
    private void StoreSessionData(int startLba, byte[] data)
    {
        if (startLba == 0)
        {
            DataDiscImage = data;
            return;
        }
        _laterSessionData.RemoveAll(e => e.StartLba == startLba);
        _laterSessionData.Add((startLba, data));
    }

    /// <summary>The recorded data session whose track holds <paramref name="lba"/>, or null.</summary>
    private DataSession? FindDataSession(int lba) =>
        _dataSessions.FirstOrDefault(d => lba >= d.TrackStartLba && lba < d.TrackStartLba + d.TrackSectors);

    private bool TryFindRecorded(int lba, int count, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? source, out int offset)
    {
        if (DataDiscImage is { } first && lba >= 0 && (long)(lba + count) * 2048 <= first.Length)
        {
            source = first;
            offset = lba * 2048;
            return true;
        }
        foreach (var (start, data) in _laterSessionData)
        {
            if (lba >= start && (long)(lba - start + count) * 2048 <= data.Length)
            {
                source = data;
                offset = (lba - start) * 2048;
                return true;
            }
        }
        source = null;
        offset = 0;
        return false;
    }

    /// <summary>Where the session after one ending (lead-out included) at <paramref name="endLba"/> starts.</summary>
    private int NextSessionStart(int sessionNumber, int endLba) =>
        IsDvdPlusR ? endLba + DvdPlusRSessionGapSectors
        : WritesLikeDvd
            ? endLba + (sessionNumber == 1 ? DvdFirstSessionGapSectors : DvdLaterSessionGapSectors)
            : endLba + (sessionNumber == 1 ? CdFirstSessionGapSectors : CdLaterSessionGapSectors);

    // ---- DVD writing ----

    /// <summary>RESERVE TRACK fails with 5/24/00.</summary>
    public bool RejectsReserveTrack { get; set; }

    /// <summary>SET STREAMING fails with 5/20/00, as on drives that only take SET CD SPEED.</summary>
    public bool RejectsSetStreaming { get; set; }

    /// <summary>The finalize function (101b on DVD+R, 110b on BD-R) fails with 5/24/00; libburn's cookbook reports drives that refuse it.</summary>
    public bool RejectsFinalize { get; set; }

    /// <summary>CLOSE SESSION answers 2/04/07 (operation in progress) this many times first, as some drives do.</summary>
    public int CloseSessionBusyResponses { get; set; }

    /// <summary>Sectors reserved with RESERVE TRACK for a DVD-R Disc-At-Once track; 0 when none.</summary>
    public int ReservedSectors { get; private set; }

    /// <summary>The last SET STREAMING performance descriptor received (28 bytes).</summary>
    public byte[]? LastPerformanceDescriptor { get; private set; }

    // ---- DVD+RW ----

    /// <summary>READ DISC INFORMATION byte 7 for a DVD+RW: 0 never formatted, 1 partly (stopped), 2 formatting, 3 formatted.</summary>
    public int BackgroundFormatStatus { get; set; } = 3;

    /// <summary>FORMAT UNIT fails with 5/24/00.</summary>
    public bool RejectsFormatUnit { get; set; }

    /// <summary>SEND OPC INFORMATION (0x54) fails with 5/20/00.</summary>
    public bool RejectsSendOpc { get; set; }

    /// <summary>SEND OPC INFORMATION (0x54) commands accepted.</summary>
    public int SendOpcCount { get; private set; }

    /// <summary>FORMAT UNIT commands accepted.</summary>
    public int FormatUnitCount { get; private set; }

    /// <summary>The last FORMAT UNIT parameter list accepted (12 bytes).</summary>
    public byte[]? LastFormatParameters { get; private set; }

    private bool IsDvdPlusRw => Profile == NativeTaoDataWriter.ProfileDvdPlusRw;

    /// <summary>DVD+RW, DVD-RW in restricted overwrite mode and DVD-RAM: written anywhere, no sessions.</summary>
    private bool IsOverwritable => Profile is NativeTaoDataWriter.ProfileDvdPlusRw or NativeTaoDataWriter.ProfileDvdMinusRwRestricted
        or NativeTaoDataWriter.ProfileDvdRam or NativeTaoDataWriter.ProfileBdRe;

    /// <summary>State of a DVD-RW in restricted overwrite mode (libburn's cookbook).</summary>
    public enum RestrictedOverwriteState { Formatted, PartlyFormatted, Intermediate }

    /// <summary>DVD-RW restricted overwrite: formatted, partly formatted (format 13h expands it) or intermediate.</summary>
    public RestrictedOverwriteState OverwriteState { get; set; } = RestrictedOverwriteState.Formatted;

    /// <summary>DVD-RW partly formatted: sectors that can be written before it is expanded.</summary>
    public int PartlyFormattedSectors { get; set; }

    /// <summary>
    /// DVD-RAM: false makes it a never-formatted disc. It refuses writes (5/30/10) until FORMAT UNIT type 00h has run,
    /// and, when <see cref="FormatCapacitiesResponse"/> is null, READ FORMAT CAPACITIES describes it from this state
    /// (<see cref="BuildDvdRamFormatCapacities"/>).
    /// </summary>
    public bool RamFormatted { get; set; } = true;

    /// <summary>
    /// DVD-RAM: how many TEST UNIT READY polls answer 2/04/04 (format in progress, with the progress indication in
    /// sense bytes 15–17) after a FORMAT UNIT with Immed; WRITE and READ (10) get the same answer meanwhile. The disc
    /// counts as formatted once the last of them has been answered.
    /// </summary>
    public int RamFormatBusyPolls { get; set; } = 4;

    /// <summary>The progress fractions (0 to 65,535 of 65,536) sent in the 2/04/04 answers so far.</summary>
    public List<int> FormatProgressSent { get; } = new();

    private int _ramFormatPollsLeft;

    /// <summary>
    /// A READ FORMAT CAPACITIES reply for a DVD-RAM (MMC-5 6.24.3): the current/maximum descriptor (type 01b
    /// unformatted, with the most the disc can be formatted to, or 10b formatted) with block length 2,048, then one
    /// formattable descriptor of format type 00h (full format) whose type-dependent parameter is the block length
    /// 2,048.
    /// </summary>
    public static byte[] BuildDvdRamFormatCapacities(int blocks, bool formatted)
    {
        byte[] r = new byte[4 + 16];
        r[3] = 16;
        BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(4), blocks);
        r[8] = (byte)(formatted ? 2 : 1);
        r[10] = 0x08; // block length 2,048
        BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(12), blocks);
        r[16] = NativeWriteCommands.FormatTypeDefault << 2;
        r[18] = 0x08; // type-dependent parameter: block length 2,048
        return r;
    }

    /// <summary>
    /// READ FORMAT CAPACITIES of a BD-R built from <see cref="BdRFormatOffers"/> (MMC-6 6.24.3): the current/maximum
    /// descriptor (unformatted until FORMAT UNIT ran, then formatted) and, while unformatted, one formattable descriptor per
    /// offer with its format type in byte 4 bits 7-2 and the 24-bit type-dependent parameter in bytes 5-7. Null when no
    /// offers were configured.
    /// </summary>
    private byte[]? BuildBdRFormatCapacities()
    {
        if (!IsBdR || BdRFormatOffers is not { } offers)
        {
            return null;
        }
        int offered = BdRFormatted ? 0 : offers.Length;
        byte[] r = new byte[4 + 8 + 8 * offered];
        r[3] = (byte)(8 + 8 * offered);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(4), (uint)Capacity);
        r[8] = (byte)(BdRFormatted ? 2 : 1);
        r[10] = 0x08; // block length 2,048
        for (int i = 0; i < offered; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(12 + 8 * i), (uint)offers[i].Blocks);
            r[16 + 8 * i] = (byte)(offers[i].Type << 2);
            r[17 + 8 * i] = (byte)(offers[i].TypeParameter >> 16);
            r[18 + 8 * i] = (byte)(offers[i].TypeParameter >> 8);
            r[19 + 8 * i] = (byte)offers[i].TypeParameter;
        }
        return r;
    }

    /// <summary>A READ FORMAT CAPACITIES reply: the current/maximum descriptor plus the formattable descriptors given.</summary>
    public static byte[] BuildFormatCapacities(int blocks, bool formatted, params (byte Type, int Blocks)[] formattable)
    {
        byte[] r = new byte[4 + 8 + 8 * formattable.Length];
        r[3] = (byte)(8 + 8 * formattable.Length);
        BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(4), blocks);
        r[8] = (byte)(formatted ? 2 : 1);
        r[10] = 0x08; // block length 2,048
        for (int i = 0; i < formattable.Length; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(12 + 8 * i), formattable[i].Blocks);
            r[16 + 8 * i] = (byte)(formattable[i].Type << 2);
        }
        return r;
    }

    /// <summary>
    /// A READ FORMAT CAPACITIES reply for a DVD+RW: the current/maximum descriptor (formatted or not, 2,048-byte
    /// blocks) and one formattable descriptor of type 26h.
    /// </summary>
    public static byte[] BuildDvdPlusRwFormatCapacities(int blocks, bool formatted)
    {
        byte[] r = new byte[4 + 16];
        r[3] = 16;
        BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(4), blocks);
        r[8] = (byte)(formatted ? 2 : 1);
        r[10] = 0x08; // block length 2,048
        BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(12), blocks);
        r[16] = NativeWriteCommands.FormatTypeDvdPlusRw << 2;
        return r;
    }

    private bool _dvdModeSet;     // MODE SELECT chose Disc-At-Once or incremental for a DVD-R/-RW
    private bool _dvdTrackClosed; // CLOSE TRACK received for the flushed DVD track

    // ---- Data discs (READ (10)) ----

    /// <summary>
    /// The 2,048-byte user data of a recorded data disc, from LBA 0. READ (10) reads it; null means no data disc.
    /// <see cref="ReadErrorAtLba"/> and <see cref="ReadBackDifferenceAtLba"/> apply to it too.
    /// </summary>
    public byte[]? DataDiscImage { get; set; }

    /// <summary>READ (10) with the FUA bit set fails with 5/24/00 (invalid field in CDB), as some drives do.</summary>
    public bool RejectsFua { get; set; }

    /// <summary>
    /// What the drive's memory still holds, by LBA: a READ (10) without FUA returns these bytes instead of the disc's,
    /// like a drive that kept the written data in its buffer. The entries are dropped once
    /// <see cref="ReadCacheCapacitySectors"/> other sectors have been read without FUA, or on <see cref="Reload"/>.
    /// </summary>
    public Dictionary<int, byte[]> StaleReadCache { get; } = new();

    /// <summary>How many other sectors must be read before <see cref="StaleReadCache"/> is pushed out.</summary>
    public int ReadCacheCapacitySectors { get; set; } = 1024;

    /// <summary>An adapter that passes less per command than the usual 64 KiB.</summary>
    public int? MaxTransferBytesOverride { get; set; }

    /// <summary>The buffer size the drive reports with READ BUFFER CAPACITY.</summary>
    public int BufferCapacityBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Refuse READ BUFFER CAPACITY (0x5C) with 5/20/00 (Invalid Command Operation Code).</summary>
    public bool RejectsReadBufferCapacity { get; set; }

    /// <summary>Fixed buffer fill percentage (0-100) reported by READ BUFFER CAPACITY (0x5C), or null for default.</summary>
    public double? SimulatedBufferFillPercent { get; set; }

    /// <summary>Explicit blank buffer bytes reported by READ BUFFER CAPACITY (0x5C), or null for default.</summary>
    public int? BufferBlankBytesOverride { get; set; }

    /// <summary>Optional dynamic callback computing buffer fill percentage (0-100) from <see cref="WriteCommandCount"/>.</summary>
    public Func<int, double>? BufferFillPercentByWriteCount { get; set; }

    /// <summary>Total READ BUFFER CAPACITY (0x5C) commands received by this virtual drive.</summary>
    public int ReadBufferCapacityCommands { get; private set; }

    /// <summary>Every READ (10) received: start, count and whether FUA was set.</summary>
    public List<(int Lba, int Count, bool Fua)> Read10Log { get; } = new();

    /// <summary>
    /// Raw 2,352-byte sectors still held in the drive's write/read RAM buffer, by LBA: a READ CD returns these
    /// bytes instead of the disc's content until evicted by <see cref="ReadCacheCapacitySectors"/> cache misses or
    /// <see cref="Reload"/>.
    /// </summary>
    public Dictionary<int, byte[]> StaleRawReadCache { get; } = new();

    /// <summary>Every READ CD received: start LBA, sector count, expected sector type, and main channel byte.</summary>
    public List<(int Lba, int Count, byte ExpectedSectorType, byte MainChannel)> ReadCdLog { get; } = new();

    /// <summary>Total SYNCHRONIZE CACHE (10) commands accepted by this virtual drive.</summary>
    public int SynchronizeCacheCount { get; private set; }

    private int _cacheMissesSinceFill;
    private int _rawCacheMissesSinceFill;

    // ---- What happened ----

    public List<byte> CommandsReceived { get; } = new();
    public MemoryStream LeadInWritten { get; } = new();
    public MemoryStream ProgramAreaWritten { get; } = new();

    /// <summary>
    /// The program area as it lies on the disc: what was sent (<see cref="ProgramAreaWritten"/>, from LBA -150) moved
    /// by <see cref="WriteOffsetSamples"/>, with silence where nothing landed.
    /// </summary>
    private byte[]? _onDisc;
    private long _onDiscFor = -1;
    private int _onDiscWriteOffset;
    private int _onDiscDataEndLba;

    private byte[] OnDiscCached()
    {
        if (_onDisc == null || _onDiscFor != ProgramAreaWritten.Length || _onDiscWriteOffset != WriteOffsetSamples || _onDiscDataEndLba != _recordedDataEndLba)
        {
            _onDisc = BuildRecordedProgram(includeLeadOutOverflow: true);
            _onDiscFor = ProgramAreaWritten.Length;
            _onDiscWriteOffset = WriteOffsetSamples;
            _onDiscDataEndLba = _recordedDataEndLba;
        }
        return _onDisc;
    }

    public byte[] RecordedProgram() => BuildRecordedProgram(includeLeadOutOverflow: false);

    private byte[] BuildRecordedProgram(bool includeLeadOutOverflow)
    {
        ReadOnlySpan<byte> sent = ProgramAreaWritten.GetBuffer().AsSpan(0, (int)ProgramAreaWritten.Length);
        int dataBytes = _recordedDataEndLba > SaoAudioLayout.FirstWritableLba
            ? Math.Min(sent.Length, (_recordedDataEndLba - SaoAudioLayout.FirstWritableLba) * 2352)
            : 0;
        int shift = WriteOffsetSamples * 4;
        int extra = includeLeadOutOverflow && shift > 0 && sent.Length > dataBytes ? shift : 0;
        byte[] onDisc = new byte[sent.Length + extra];
        if (dataBytes > 0)
        {
            sent.Slice(0, dataBytes).CopyTo(onDisc);
        }
        int from = Math.Max(dataBytes, dataBytes - shift);
        int to = Math.Min(sent.Length, onDisc.Length - shift);
        if (to > from)
        {
            sent.Slice(from, to - from).CopyTo(onDisc.AsSpan(from + shift));
        }
        return onDisc;
    }
    public byte[]? AcceptedCueSheet => _cue?.Raw;
    public int WriteCommandCount { get; private set; }
    public bool SessionClosed { get; private set; }
    public ReadOnlySpan<byte> CurrentModePage05 => _modePage05;
    public ReadOnlySpan<byte> CurrentModePage01 => _modePage01;
    public byte ModePage01ReadRetryCount => _modePage01[3];
    public bool ModePage01RawDamagedReturnEnabled => (_modePage01[2] & (ModePage01Parameters.FlagTb | ModePage01Parameters.FlagDcr)) == (ModePage01Parameters.FlagTb | ModePage01Parameters.FlagDcr);

    /// <summary>
    /// Builds a Mode 1 2,352-byte raw sector from the user data at <paramref name="lba"/>, flips
    /// <paramref name="rawByteOffset"/> by <paramref name="xorMask"/>, and registers it in <see cref="CorruptedRawSectors"/>.
    /// </summary>
    public void InjectCorruptedMode1Sector(int lba, int rawByteOffset, byte xorMask = 0x5A)
    {
        if (lba < 0 || !TryFindRecorded(lba, 1, out byte[]? source, out int offset))
        {
            throw new ArgumentOutOfRangeException(nameof(lba), lba, "No recorded data sector found at LBA.");
        }
        if (rawByteOffset is < 0 or >= 2352)
        {
            throw new ArgumentOutOfRangeException(nameof(rawByteOffset));
        }

        byte[] raw = CdBurner.Core.Images.RawSectorCodec.Convert2048To2352Mode1(source.AsSpan(offset, 2048), lba);
        raw[rawByteOffset] ^= xorMask;
        CorruptedRawSectors[lba] = raw;
    }

    /// <summary>True once audio has really been recorded (not just test-written).</summary>
    public bool Recorded { get; private set; }

    /// <summary>The last write speed set with SET CD SPEED, in kB/s.</summary>
    public int? WriteSpeedSet { get; private set; }

    /// <summary>Tracks of the recorded disc: number, INDEX 01 address and cue sheet control bits.</summary>
    public IReadOnlyList<(byte TrackNumber, int Index01Lba, byte CueControl)> RecordedTracks => _recordedTracks;

    public int RecordedLeadOutLba { get; private set; }

    /// <summary>The cue sheet the recorded disc was written from.</summary>
    public byte[]? RecordedCueSheet { get; private set; }

    private List<(byte TrackNumber, int Index01Lba, byte CueControl)> _recordedTracks = new();
    private int _recordedDataEndLba = SaoAudioLayout.FirstWritableLba;
    private SaoDataMode _recordedDataMode;
    private byte _recordedSessionFormat;
    private bool _recordedCdText;

    /// <summary>Ejecting and reloading the disc: the drive forgets a simulated session.</summary>
    public void Reload()
    {
        if (!Recorded)
        {
            DiscStatus = 0;
            _recordedDataMode = SaoDataMode.None;
            _recordedSessionFormat = 0;
        }
        _cue = null;
        StaleReadCache.Clear();
        StaleRawReadCache.Clear();
        _cacheMissesSinceFill = 0;
        _rawCacheMissesSinceFill = 0;
    }

    public ScsiExecutionResult ExecuteCommand(ReadOnlySpan<byte> cdb, Span<byte> dataBuffer, byte dataDirection, TimeSpan timeout)
    {
        byte op = cdb[0];
        CommandsReceived.Add(op);

        if (dataBuffer.Length > (MaxTransferBytesOverride ?? MaxTransferBytes))
        {
            return ScsiExecutionResult.Failed(87, "The parameter is incorrect (transfer larger than the adapter allows).");
        }

        if (!MediaPresent && op is not (0x12 or 0x1B or 0x46 or 0x5A or 0x55 or 0x5C))
        {
            return Sense(0x02, 0x3A, 0x00);
        }
        if (_unitAttention628Pending && op is not (0x12 or 0x1B or 0x46 or 0x5A or 0x55 or 0x5C))
        {
            if (!(op == 0x00 && NotReadyResponses > 0))
            {
                _unitAttention628Pending = false;
                return Sense(0x06, 0x28, 0x00);
            }
        }

        return op switch
        {
            0x00 => TestUnitReady(),
            MmcCommandBuilder.OpCodeInquiry => Inquiry(cdb, dataBuffer),
            MmcCommandBuilder.OpCodeStartStopUnit => StartStopUnit(cdb),
            0x25 => ReadCapacity10(dataBuffer),
            0x2B => Seek10(cdb),
            0x46 => GetConfiguration(cdb, dataBuffer),
            0x51 => ReadDiscInformation(dataBuffer),
            MmcCommandBuilder.OpCodeSendOpcInformation => SendOpcInformation(cdb),
            0x5A => ModeSense(cdb, dataBuffer),
            NativeWriteCommands.OpCodeModeSelect10 => ModeSelect(dataBuffer),
            NativeWriteCommands.OpCodeSendCueSheet => SendCueSheet(cdb, dataBuffer),
            NativeWriteCommands.OpCodeWrite10 => TimedWrite(cdb, dataBuffer, timeout),
            MmcCommandBuilder.OpCodeWrite12 => TimedWrite(cdb, dataBuffer, timeout),
            NativeWriteCommands.OpCodeReadBufferCapacity => ReadBufferCapacity(cdb, dataBuffer),
            0x35 => SynchronizeCache(),
            0xBE => ReadCdTimed(cdb, dataBuffer),
            0x28 => Read10(cdb, dataBuffer),
            0x43 => ReadToc(cdb, dataBuffer),
            0x42 => ReadSubChannel(cdb, dataBuffer),
            MmcMediaReport.OpCodeReadFormatCapacities => CannedResponse(
                FormatCapacitiesResponse ?? (Profile == NativeTaoDataWriter.ProfileDvdRam ? BuildDvdRamFormatCapacities(Capacity, RamFormatted) : null)
                    ?? BuildBdRFormatCapacities(), dataBuffer),
            MmcMediaReport.OpCodeGetPerformance when cdb.Length >= 11 && cdb[10] == MmcMediaReport.PerformanceTypeWriteSpeed
                => CannedResponse(WriteSpeedPerformanceResponse, dataBuffer),
            0xBB => SetCdSpeed(cdb),
            MmcCommandBuilder.OpCodeReadTrackInformation => ReadTrackInformation(cdb, dataBuffer),
            NativeWriteCommands.OpCodeCloseTrackSession => CloseTrackSession(cdb),
            NativeWriteCommands.OpCodeReserveTrack => ReserveTrack(cdb),
            NativeWriteCommands.OpCodeFormatUnit => FormatUnit(cdb, dataBuffer),
            MmcCommandBuilder.OpCodeReadDiscStructure => ReadDiscStructure(cdb, dataBuffer),
            NativeWriteCommands.OpCodeSendDiscStructure => SendDiscStructure(cdb, dataBuffer),
            NativeWriteCommands.OpCodeSetStreaming => SetStreaming(cdb, dataBuffer),
            0xF3 => HandleQualityScanF3(cdb, dataBuffer),
            0xDF when cdb.Length >= 5 && cdb[2] == VendorBookTypeController.SubCommandLiteOnBookType
                => HandleLiteOnBookTypeDf(cdb, dataBuffer),
            0xDF => HandleQualityScanDf(cdb, dataBuffer),
            VendorBookTypeController.OpCodeLgBookTypeQuery => HandleLgBookTypeQueryFa(cdb, dataBuffer),
            VendorBookTypeController.OpCodeLgBookTypeSet => HandleLgBookTypeSetFc(cdb, dataBuffer),
            _ => Sense(0x05, 0x20, 0x00) // invalid command operation code
        };
    }

    public void Dispose()
    {
    }

    /// <summary>Raw READ FORMAT CAPACITIES reply; null makes the drive refuse the command (5/20/00), as many do for write-once discs.</summary>
    public byte[]? FormatCapacitiesResponse { get; set; }

    /// <summary>Raw GET PERFORMANCE type 03h reply; null makes the drive refuse it.</summary>
    public byte[]? WriteSpeedPerformanceResponse { get; set; }

    private ScsiExecutionResult CannedResponse(byte[]? response, Span<byte> data)
    {
        if (response == null)
        {
            return Sense(0x05, 0x20, 0x00);
        }
        int length = Math.Min(response.Length, data.Length);
        response.AsSpan(0, length).CopyTo(data);
        return Good((uint)length);
    }

    private ScsiExecutionResult TestUnitReady()
    {
        if (_ramFormatPollsLeft > 0)
        {
            return RamFormatInProgress(countPoll: true);
        }
        if (NotReadyResponses > 0)
        {
            NotReadyResponses--;
            return Sense(0x02, 0x04, 0x01);
        }
        if (_qualityScanHadActivity)
        {
            QualityScanTeardownReadyCount++;
        }
        return Good(0);
    }

    private ScsiExecutionResult Inquiry(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        byte[] response = new byte[36];
        response[0] = 0x05; // CD/DVD optical device
        response[1] = 0x80; // removable
        response[2] = 0x05; // SPC-3
        response[3] = 0x32;
        response[4] = 31;
        WriteAsciiField(response.AsSpan(8, 8), InquiryVendorId);
        WriteAsciiField(response.AsSpan(16, 16), InquiryProductId);
        WriteAsciiField(response.AsSpan(32, 4), InquiryProductRevision);
        int alloc = cdb.Length >= 5 ? (cdb[3] << 8) | cdb[4] : 36;
        int len = Math.Min(Math.Min(response.Length, data.Length), alloc > 0 ? alloc : 36);
        response.AsSpan(0, len).CopyTo(data);
        return Good((uint)len);
    }

    private static void WriteAsciiField(Span<byte> target, string value)
    {
        target.Fill((byte)' ');
        byte[] ascii = System.Text.Encoding.ASCII.GetBytes(value ?? string.Empty);
        ascii.AsSpan(0, Math.Min(ascii.Length, target.Length)).CopyTo(target);
    }

    private int RecordedSectorCount()
    {
        if (_cue != null) return _cue.LeadOutLba;
        if (_dataSessions.Count > 0) return _dataSessions[^1].TrackStartLba + _dataSessions[^1].TrackSectors;
        if (DataDiscImage != null) return DataDiscImage.Length / 2048;
        return Capacity;
    }

    private ScsiExecutionResult ReadCapacity10(Span<byte> data)
    {
        if (BdWriteNotCurrentUntilFormatted && Profile == NativeTaoDataWriter.ProfileBdRe && !BdReFormatted)
        {
            return Sense(0x03, 0x31, 0x00);
        }
        int total = RecordedSectorCount();
        uint lastLba = total > 0 ? (uint)(total - 1) : 0u;
        byte[] r = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(0, 4), lastLba);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(4, 4), 2048u);
        return CopyOut(r, data);
    }

    private ScsiExecutionResult Seek10(ReadOnlySpan<byte> cdb)
    {
        int lba = cdb.Length >= 6 ? BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4)) : 0;
        _timingHeadLba = Math.Max(0, lba);
        _qualityScanCursorLba = Math.Max(0, lba);
        if (_qualityScanHadActivity && lba == 0)
        {
            QualityScanStopCommandCount++;
        }
        return Good(0);
    }

    private ScsiExecutionResult HandleQualityScanF3(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (RejectsQualityScanF3 || cdb.Length < 12 || cdb[1] != 0x0E)
        {
            return Sense(0x05, 0x20, 0x00);
        }

        if (!_qualityScanHadActivity)
        {
            // First 0xF3 0x0E call is the probe/start command.
            _qualityScanHadActivity = true;
            _qualityScanPollCount = 0;
            byte[] initReply = new byte[16];
            return CopyOut(initReply, data);
        }

        _qualityScanPollCount++;
        if (QualityScanWin32ErrorAtPoll is int winErrPoll && _qualityScanPollCount >= winErrPoll)
        {
            return ScsiExecutionResult.Failed(121, "Simulated Win32 timeout during quality scan.");
        }

        int total = Math.Max(1, RecordedSectorCount());
        if (QualityScanStalePollsRemaining > 0)
        {
            QualityScanStalePollsRemaining--;
            return BuildF3SampleReply(_qualityScanCursorLba, 0, 0, data);
        }

        int step = QualityScanStepSectors ?? (IsDvd ? 128 : IsBluRay ? 32 : 75);
        int start = _qualityScanCursorLba;
        int next = Math.Min(total, start + step);
        if (QualityScanErrorAtLba is int errLba && errLba >= start && errLba < next)
        {
            return Sense(0x03, 0x11, 0x00);
        }

        _qualityScanCursorLba = next;
        int badHits = CountQualityIssues(start, next);
        int primary = IsDvd ? 6 + (badHits * 150) : IsBluRay ? 10 + (badHits * 180) : 4 + (badHits * 120);
        int secondary = IsDvd ? badHits * 3 : IsBluRay ? badHits * 14 : badHits * 5;
        return BuildF3SampleReply(next, primary, secondary, data);
    }

    private ScsiExecutionResult BuildF3SampleReply(int lba, int primary, int secondary, Span<byte> data)
    {
        byte[] r = new byte[16];
        if (!IsDvd && !IsBluRay)
        {
            r[1] = (byte)(lba / 4500);
            r[2] = (byte)((lba / 75) % 60);
            r[3] = (byte)(lba % 75);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(0, 4), (uint)Math.Max(0, lba));
        }

        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(4, 2), (ushort)Math.Clamp(primary, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6, 2), (ushort)Math.Clamp(secondary, 0, ushort.MaxValue));
        return CopyOut(r, data);
    }

    private ScsiExecutionResult HandleQualityScanDf(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (RejectsQualityScanDf || cdb.Length < 3)
        {
            return Sense(0x05, 0x20, 0x00);
        }

        byte sub1 = cdb[1];
        byte sub2 = cdb[2];

        // End scan: DF A3 01
        if (sub1 == 0xA3 && sub2 == 0x01)
        {
            _qualityScanDfArmed = false;
            QualityScanStopCommandCount++;
            return CopyOut(new byte[256], data);
        }

        // Init A: DF A3 00
        if (sub1 == 0xA3 && sub2 == 0x00)
        {
            _qualityScanHadActivity = true;
            _qualityScanPollCount = 0;
            _qualityScanCursorLba = 0;
            _qualityScanDfArmed = false;
            return CopyOut(new byte[256], data);
        }

        // Init B..E: DF A0
        if (sub1 == 0xA0)
        {
            _qualityScanDfArmed = true;
            return CopyOut(new byte[256], data);
        }

        // Reset interval: DF 97
        if (sub1 == 0x97)
        {
            _latchedDfC1 = 0;
            _latchedDfC2 = 0;
            _latchedDfCu = 0;
            return CopyOut(new byte[256], data);
        }

        // Read interval latch: DF 82 09
        if (sub1 == 0x82 && sub2 == 0x09)
        {
            if (!_qualityScanDfArmed)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            _qualityScanPollCount++;
            if (QualityScanWin32ErrorAtPoll is int winErrPoll && _qualityScanPollCount >= winErrPoll)
            {
                return ScsiExecutionResult.Failed(121, "Simulated Win32 timeout during 0xDF quality scan.");
            }
            int total = Math.Max(1, RecordedSectorCount());
            int step = QualityScanStepSectors ?? 75;
            int start = _qualityScanCursorLba;
            int next = Math.Min(total, start + step);
            if (QualityScanErrorAtLba is int errLba && errLba >= start && errLba < next)
            {
                return Sense(0x03, 0x11, 0x00);
            }
            _qualityScanCursorLba = next;
            int badHits = CountQualityIssues(start, next);
            _latchedDfC1 = 5 + (badHits * 130);
            _latchedDfC2 = badHits * 4;
            _latchedDfCu = badHits > 1 ? 1 : 0;
            return CopyOut(new byte[256], data);
        }

        // Get latched interval counters: DF 82 05
        if (sub1 == 0x82 && sub2 == 0x05)
        {
            byte[] r = new byte[256];
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(0, 2), (ushort)Math.Clamp(_latchedDfC1, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(2, 2), (ushort)Math.Clamp(_latchedDfC2, 0, ushort.MaxValue));
            r[4] = (byte)Math.Clamp(_latchedDfCu, 0, 255);
            return CopyOut(r, data);
        }

        return Sense(0x05, 0x24, 0x00);
    }

    private bool IsLiteOnBookTypeEnabled() =>
        !RejectsVendorBookType &&
        (SupportsLiteOnBookType ?? BookTypeDriveAllowList.Evaluate(InquiryVendorId, InquiryProductId)?.Family == BookTypeDriveFamily.LiteOnMediaTek);

    private bool IsLgBookTypeEnabled() =>
        !RejectsVendorBookType &&
        (SupportsLgBookType ?? BookTypeDriveAllowList.Evaluate(InquiryVendorId, InquiryProductId)?.Family == BookTypeDriveFamily.LgHlDtSt);

    private static DvdBookType DefaultBookTypeForProfile(ushort profile) => profile switch
    {
        0x0010 => DvdBookType.DvdRom,
        0x0012 => DvdBookType.DvdRam,
        0x0011 or 0x0015 or 0x0016 => DvdBookType.DvdMinusR,
        0x0013 or 0x0014 => DvdBookType.DvdMinusRw,
        0x001A or 0x002A => DvdBookType.DvdPlusRw,
        0x001B => DvdBookType.DvdPlusR,
        0x002B => DvdBookType.DvdPlusRDualLayer,
        _ => DvdBookType.DvdRom
    };

    private ScsiExecutionResult HandleLiteOnBookTypeDf(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (!IsLiteOnBookTypeEnabled() || cdb.Length < 5)
        {
            return Sense(0x05, 0x20, 0x00);
        }

        if (cdb[3] == 0x01)
        {
            DvdBookType = cdb[4] == 0x01 ? DvdBookType.DvdRom : DefaultBookTypeForProfile(Profile);
            return Good(0);
        }

        if (cdb[3] == 0x00)
        {
            byte[] reply = new byte[VendorBookTypeController.LiteOnQueryLength];
            reply[0] = (byte)(DvdBookType == DvdBookType.DvdRom ? 0x01 : 0x00);
            return CopyOut(reply, data);
        }

        return Sense(0x05, 0x24, 0x00);
    }

    private ScsiExecutionResult HandleLgBookTypeQueryFa(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (!IsLgBookTypeEnabled() || cdb.Length < 10)
        {
            return Sense(0x05, 0x20, 0x00);
        }

        byte[] reply = new byte[VendorBookTypeController.LgVectorLength];
        if (DvdBookType != DvdBookType.DvdRom)
        {
            reply[0] = 0xA0;
            reply[1] = 0xE0;
        }
        return CopyOut(reply, data);
    }

    private ScsiExecutionResult HandleLgBookTypeSetFc(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> list)
    {
        if (!IsLgBookTypeEnabled() || cdb.Length < 10)
        {
            return Sense(0x05, 0x20, 0x00);
        }

        if (cdb[2] != (byte)'+' || cdb[3] != (byte)'R' || cdb[4] != (byte)'T' || cdb[5] != (byte)'B' || list.Length < 4)
        {
            return Sense(0x05, 0x24, 0x00);
        }

        bool dvdRom = Profile == NativeTaoDataWriter.ProfileDvdPlusRDualLayer
            ? (list[1] & 0xF0) == 0
            : (list[0] & 0xF0) == 0;
        DvdBookType = dvdRom ? DvdBookType.DvdRom : DefaultBookTypeForProfile(Profile);
        return Good(0);
    }

    private int CountQualityIssues(int startLba, int endLba)
    {
        int hits = 0;
        foreach (int lba in MarginalLbas)
        {
            if (lba >= startLba && lba < endLba) hits++;
        }
        if (ReadErrorAtLba is int bad && bad >= startLba && bad < endLba)
        {
            hits += 2;
        }
        return hits;
    }

    /// <summary>
    /// START STOP UNIT: eject opens the tray (no disc until it is loaded again); load closes it only on a drive that
    /// can (<see cref="CanLoadTray"/>) and, like a real reload, clears a simulated session. Spin up/down: accepted.
    /// </summary>
    private ScsiExecutionResult StartStopUnit(ReadOnlySpan<byte> cdb)
    {
        bool loadEject = (cdb[4] & 0x02) != 0, start = (cdb[4] & 0x01) != 0;
        if (!loadEject)
        {
            return Good(0);
        }
        if (!start)
        {
            MediaPresent = false;
            _unitAttention628Pending = false;
            TrayEjects++;
            return Good(0);
        }
        if (!CanLoadTray)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        MediaPresent = DiscInTray;
        TrayLoads++;
        Reload();
        _unitAttention628Pending = DiscInTray;
        NotReadyResponses = Math.Max(NotReadyResponses, 2); // spinning up after the load
        return Good(0);
    }

    private ScsiExecutionResult SendOpcInformation(ReadOnlySpan<byte> cdb)
    {
        if (RejectsSendOpc)
        {
            return Sense(0x05, 0x20, 0x00);
        }
        if (cdb.Length < 10 || (cdb[1] & 0xFE) != 0)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        SendOpcCount++;
        return Good(0);
    }

    private ScsiExecutionResult GetConfiguration(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        int rt = cdb[1] & 0x03;
        ushort start = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(2, 2));
        var descriptors = new List<byte[]>();

        void Add(ushort code, byte flags, bool current)
        {
            if (rt == 2 ? code != start : code < start) return;
            descriptors.Add(new byte[] { (byte)(code >> 8), (byte)code, (byte)(0x04 | (current ? 0x01 : 0x00)), 4, flags, 0, 0, 0 });
        }

        // Removable Medium: loading mechanism in bits 7-5, Load bit 4, Eject bit 3, Lock bit 0 (as the GP60NB50: 0x29).
        Add(0x0003, (byte)((LoadingMechanism << 5) | (CanLoadTray ? 0x10 : 0) | 0x08 | 0x01), true);

        bool cd = Profile is NativeSaoAudioWriter.ProfileCdR or NativeSaoAudioWriter.ProfileCdRw;
        bool dvdMinus = Profile is NativeTaoDataWriter.ProfileDvdMinusR or NativeTaoDataWriter.ProfileDvdMinusRwSequential
            or NativeTaoDataWriter.ProfileDvdMinusRDualLayer or NativeTaoDataWriter.ProfileDvdMinusRDualLayerJump;
        Add(NativeTaoDataWriter.FeatureIncrementalStreaming, 0, dvdMinus && OffersIncremental);
        Add(MmcCommandBuilder.FeatureTrackAtOnce, (byte)((OffersBufferUnderrunFree ? 0x40 : 0) | (OffersTestWrite ? 0x04 : 0)), cd && OffersTrackAtOnce);
        if (OffersSessionAtOnce)
        {
            byte flags = (byte)((OffersBufferUnderrunFree ? 0x40 : 0) | 0x20 | (OffersTestWrite ? 0x04 : 0) | 0x02 | (OffersRwSubchannel ? 0x01 : 0));
            Add(MmcCommandBuilder.FeatureCdMastering, flags, cd);
        }
        if (OffersBdWrite)
        {
            Add(MmcCommandBuilder.FeatureBdWrite, 0, BdWriteCurrent); // a drive that only reads Blu-ray does not list it
        }
        // DVD-R/-RW Write: BUF bit 6, RDL bit 3 (DVD-R DL), Test Write bit 2, DVD-RW bit 1 (MMC-5 feature 002Fh).
        Add(MmcCommandBuilder.FeatureDvdRecordableWrite,
            (byte)((OffersBufferUnderrunFree ? 0x40 : 0) | 0x08 | (OffersTestWrite ? 0x04 : 0) | (Profile == NativeTaoDataWriter.ProfileDvdMinusRwSequential ? 0x02 : 0)),
            dvdMinus);
        if (OffersLayerJump && (rt == 2 ? start == NativeTaoDataWriter.FeatureLayerJumpRecording : start <= NativeTaoDataWriter.FeatureLayerJumpRecording))
        {
            // Layer Jump Recording: bytes 4-6 reserved, byte 7 the number of link sizes, then one byte per link size,
            // padded to a multiple of four (the same layout as the link sizes of feature 0021h).
            descriptors.Add(new byte[] { 0x00, 0x33, (byte)(0x04 | (IsDvdMinusRDualLayer ? 0x01 : 0x00)), 8, 0, 0, 0, 1, WriteParametersPage.DvdPacketBlocks, 0, 0, 0 });
        }

        int length = 8 + descriptors.Sum(d => d.Length);
        byte[] response = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(response, (uint)(length - 4));
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(6), Profile);
        int o = 8;
        foreach (var d in descriptors)
        {
            d.CopyTo(response, o);
            o += d.Length;
        }
        return CopyOut(response, data);
    }

    private ScsiExecutionResult ReadDiscInformation(Span<byte> data)
    {
        byte[] r = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(r, 32);
        bool erasable = Profile is NativeSaoAudioWriter.ProfileCdRw
            or NativeTaoDataWriter.ProfileDvdMinusRwSequential
            or NativeTaoDataWriter.ProfileDvdMinusRwRestricted
            or NativeTaoDataWriter.ProfileDvdPlusRw
            or NativeTaoDataWriter.ProfileDvdRam
            or NativeTaoDataWriter.ProfileBdRe;
        r[2] = (byte)((DiscStatus & 0x03) | (erasable ? 0x10 : 0));
        r[3] = 1; r[4] = 1; r[5] = 1; r[6] = 1;
        int sessions = SessionsBeforeData + _dataSessions.Count;
        int lastTrack = _audioSessionTracks + _dataSessions.Count;
        if (_taoClosedSectors > 0)
        {
            // A flushed track whose session was not closed yet: incomplete last session (state 1).
            int incompleteTrack = lastTrack + 1;
            int count = sessions + 1;
            r[2] = (byte)((r[2] & ~0x0C) | 0x04);
            r[4] = (byte)count; r[5] = (byte)incompleteTrack; r[6] = (byte)incompleteTrack;
            r[9] = (byte)(count >> 8); r[10] = (byte)(incompleteTrack >> 8); r[11] = (byte)(incompleteTrack >> 8);
        }
        else if (sessions > 0)
        {
            // MMC READ DISC INFORMATION: byte 4 number of sessions, bytes 5/6 first and last track in the last session
            // (MSBs in bytes 9-11). An open disc counts its empty last session and the invisible track in it; byte 2
            // bits 3-2 give that session's state (00b empty, 11b complete). A closed audio session holds all its tracks.
            bool open = DiscStatus == 1 && NextSessionAddress.HasValue;
            int count = open ? sessions + 1 : sessions;
            int firstInLast = open ? lastTrack + 1 : _dataSessions.Count > 0 ? lastTrack : 1;
            int lastInLast = open ? lastTrack + 1 : lastTrack;
            r[2] |= (byte)(open ? 0x00 : 0x0C);
            r[4] = (byte)count; r[5] = (byte)firstInLast; r[6] = (byte)lastInLast;
            r[9] = (byte)(count >> 8); r[10] = (byte)(firstInLast >> 8); r[11] = (byte)(lastInLast >> 8);
        }
        if (IsDvdPlusRw)
        {
            r[7] = (byte)(BackgroundFormatStatus & 0x03);
        }
        r[17] = LeadInStart.Minute; r[18] = LeadInStart.Second; r[19] = LeadInStart.Frame;
        r[21] = LastLeadOutStart.Minute; r[22] = LastLeadOutStart.Second; r[23] = LastLeadOutStart.Frame;
        return CopyOut(r, data);
    }

    private ScsiExecutionResult ModeSense(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        byte pageCode = (byte)(cdb[2] & 0x3F);
        if (pageCode == ModePage01Parameters.PageCode)
        {
            if (RejectsModePage01)
            {
                return Sense(0x05, 0x24, 0x00);
            }

            byte[] page01 = (byte[])_modePage01.Clone();
            page01[0] |= 0x80; // PS: the page can be saved
            byte[] r01 = new byte[8 + page01.Length];
            BinaryPrimitives.WriteUInt16BigEndian(r01, (ushort)(r01.Length - 2));
            page01.CopyTo(r01, 8);
            return CopyOut(r01, data);
        }

        if (pageCode != WriteParametersPage.PageCode)
        {
            return Sense(0x05, 0x24, 0x00);
        }

        byte[] page = (byte[])_modePage05.Clone();
        page[0] |= 0x80; // PS: the page can be saved
        if (RecordsDuringTestWrite && _testWriteRequested)
        {
            page[2] |= 0x10;
        }

        byte[] r = new byte[8 + page.Length];
        BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)(r.Length - 2));
        page.CopyTo(r, 8);
        return CopyOut(r, data);
    }

    private bool _testWriteRequested;

    private ScsiExecutionResult ModeSelect(ReadOnlySpan<byte> list)
    {
        if (list.Length < 8 + 2)
        {
            return Sense(0x05, 0x1A, 0x00); // parameter list length error
        }

        int blockDescriptorLength = BinaryPrimitives.ReadUInt16BigEndian(list.Slice(6, 2));
        int offset = 8 + blockDescriptorLength;
        if (offset + 2 > list.Length)
        {
            return Sense(0x05, 0x26, 0x00);
        }

        byte pageCode = (byte)(list[offset] & 0x3F);
        if (pageCode == ModePage01Parameters.PageCode)
        {
            if (RejectsModePage01)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            if ((list[offset] & 0x80) != 0)
            {
                return Sense(0x05, 0x26, 0x00); // PS must be zero in MODE SELECT
            }

            int page01Length = list[offset + 1] + 2;
            if (page01Length != _modePage01.Length || offset + page01Length > list.Length)
            {
                return Sense(0x05, 0x26, 0x00);
            }

            byte[] page01 = list.Slice(offset, page01Length).ToArray();
            if (RejectsRawErrorRecoveryBits && (page01[2] & (ModePage01Parameters.FlagTb | ModePage01Parameters.FlagDcr)) != 0)
            {
                return Sense(0x05, 0x26, 0x00);
            }

            _modePage01 = page01;
            return Good(0);
        }

        if (IsPlusRLike || IsOverwritable)
        {
            // libburn's cookbook: no mode page 05h is sent for DVD+R (nor needed for DVD+RW). Stricter than most
            // drives, to catch one being sent.
            return Sense(0x05, 0x26, 0x00);
        }

        if (pageCode != WriteParametersPage.PageCode)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        if ((list[offset] & 0x80) != 0)
        {
            return Sense(0x05, 0x26, 0x00); // PS must be zero in MODE SELECT
        }

        int pageLength = list[offset + 1] + 2;
        if (pageLength != _modePage05.Length || offset + pageLength > list.Length)
        {
            return Sense(0x05, 0x26, 0x00);
        }

        byte[] page = list.Slice(offset, pageLength).ToArray();
        byte writeType = (byte)(page[2] & 0x0F);
        byte blockType = (byte)(page[4] & 0x0F);
        bool layerJump = writeType == WriteParametersPage.WriteTypeLayerJump && IsDvdMinusRDualLayer && OffersLayerJump;
        if ((writeType > 3 && !layerJump) || blockType is > 3 and < 8 || (blockType == 3 && RejectsDataBlockType3) ||
            page[8] is not (WriteParametersPage.SessionFormatCdDaOrCdRom or WriteParametersPage.SessionFormatCdRomXa))
        {
            return Sense(0x05, 0x26, 0x00);
        }
        if ((page[2] & 0x10) != 0 && !OffersTestWrite)
        {
            return Sense(0x05, 0x26, 0x00);
        }

        if (writeType == WriteParametersPage.WriteTypeTrackAtOnce && blockType == WriteParametersPage.DataBlockTypeMode1 &&
            (page[3] & 0x0F) != WriteParametersPage.TrackModeData)
        {
            return Sense(0x05, 0x26, 0x00); // Mode 1 blocks need a data track mode
        }
        if (!IsDvd && writeType == WriteParametersPage.WriteTypeSessionAtOnce && blockType <= WriteParametersPage.DataBlockTypeRawWithRawPw &&
            (page[3] & 0x0F) == WriteParametersPage.TrackModeDvd)
        {
            // Measured on the GP60NB50 (2026-11-21, CD-R): Session-at-Once with raw blocks and track mode 5, the mode a
            // DVD-R Disc-At-Once burn had left in the page, is refused for data block type 3 and 0 alike.
            return Sense(0x05, 0x26, 0x00);
        }
        if (blockType == WriteParametersPage.DataBlockTypeMode2Form1 &&
            (writeType != WriteParametersPage.WriteTypeTrackAtOnce || WritesLikeDvd || (page[3] & 0x0F) != WriteParametersPage.TrackModeData ||
             page[8] != WriteParametersPage.SessionFormatCdRomXa || page.Length < WriteParametersPage.SubHeaderOffset + 4))
        {
            // Mode 2 Form 1 blocks (2,048 bytes, sub-header from bytes 48-51): a CD data track in a CD-ROM XA session.
            // Only Track-at-Once is simulated; a drive that also takes them Session-at-Once is not modelled here.
            return Sense(0x05, 0x26, 0x00);
        }
        if (IsDvd)
        {
            // DVD-R/-RW: Disc-At-Once (2) or incremental (0), track mode 5, data block type 8; fixed packets of 16
            // blocks for incremental, none for Disc-At-Once (libburn's cookbook).
            bool dao = writeType == WriteParametersPage.WriteTypeSessionAtOnce;
            // Layer jump (4) on a DVD-R DL is checked like incremental: the writer's choice, not yet seen on a drive.
            bool incremental = writeType == WriteParametersPage.WriteTypeIncremental || layerJump;
            bool fixedPackets = (page[3] & 0x20) != 0;
            int packetSize = BinaryPrimitives.ReadInt32BigEndian(page.AsSpan(10, 4));
            if (!(dao || incremental) || blockType != WriteParametersPage.DataBlockTypeMode1 || (page[3] & 0x0F) != WriteParametersPage.TrackModeDvd ||
                (dao && fixedPackets) || (incremental && (!fixedPackets || packetSize != WriteParametersPage.DvdPacketBlocks || !OffersIncremental)))
            {
                return Sense(0x05, 0x26, 0x00);
            }
        }

        _testWriteRequested = (page[2] & 0x10) != 0;
        if (DropsTestWriteBit || RecordsDuringTestWrite)
        {
            page[2] &= unchecked((byte)~0x10);
        }

        _modePage05 = page;
        _dvdModeSet = IsDvd;
        ReservedSectors = 0;
        _cue = null; // new parameters need a new cue sheet
        _taoArmed = writeType == WriteParametersPage.WriteTypeTrackAtOnce;
        return Good(0);
    }

    private bool TestWriteActive => (_modePage05[2] & 0x10) != 0;

    private ScsiExecutionResult SendCueSheet(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> sheet)
    {
        int length = (cdb[6] << 16) | (cdb[7] << 8) | cdb[8];
        if (length != sheet.Length || length == 0 || length % 8 != 0)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if ((_modePage05[2] & 0x0F) != WriteParametersPage.WriteTypeSessionAtOnce)
        {
            return Sense(0x05, 0x2C, 0x00); // command sequence error: not in SAO mode
        }
        if (DiscStatus != 0)
        {
            // The GP60NB50 answers 5/30/06 here while it shows the simulated session of a test write.
            return Sense(0x05, 0x30, 0x06);
        }

        var parsed = CueSheetState.Parse(sheet, this);
        if (parsed == null)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        if (parsed.LeadOutLba > LastLeadOutStart.ToLba() + Math.Max(0, OverburnLimitSectors))
        {
            // 5/21/00 logical block address out of range: the cue sheet's lead-out is past what this drive will record.
            return Sense(0x05, 0x21, 0x00);
        }

        _cue = parsed;
        _nextLba = parsed.CdText ? LeadInStart.ToLba() : SaoAudioLayout.FirstWritableLba;
        SessionClosed = false;
        return Good(0);
    }

    private ScsiExecutionResult TimedWrite(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> data, TimeSpan timeout)
    {
        WriteTimeouts.Add(timeout);
        if (FirstWriteCalibration is { } calibration && WriteTimeouts.Count == 1 && timeout < calibration)
        {
            WriteCommandCount++;
            return ScsiExecutionResult.Failed(121, "DeviceIoControl failed with Win32 error 121.");
        }
        return Write(cdb, data);
    }

    private ScsiExecutionResult Write(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> data)
    {
        if (cdb[0] == MmcCommandBuilder.OpCodeWrite12 && RejectsWrite12)
        {
            return Sense(0x05, 0x20, 0x00);
        }
        if (WriteDelay > TimeSpan.Zero)
        {
            Thread.Sleep(WriteDelay);
        }
        WriteCommandCount++;
        if (_cue == null && IsOverwritable)
        {
            return WriteOverwrite(cdb, data);
        }
        if (cdb[0] == MmcCommandBuilder.OpCodeWrite12)
        {
            return Sense(0x05, 0x20, 0x00);
        }
        if (_cue == null && WritesLikeDvd)
        {
            return WriteDvd(cdb, data);
        }
        if (_cue == null && _taoArmed)
        {
            return WriteTrackAtOnce(cdb, data);
        }
        if (_cue == null)
        {
            return Sense(0x05, 0x2C, 0x00);
        }

        int lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
        int count = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(7, 2));
        if (lba != _nextLba)
        {
            return Sense(0x05, 0x21, 0x02); // invalid address for write
        }
        if (count == 0)
        {
            return Good(0);
        }

        bool leadIn = lba < SaoAudioLayout.FirstWritableLba;
        bool dataTrack = !leadIn && lba < _cue.DataEndLba;
        int blockSize = leadIn ? CdTextLeadInEncoder.SubChannelBytesPerSector : dataTrack ? _cue.DataBlockSize : 2352;
        if (dataTrack && lba + count > _cue.DataEndLba)
        {
            return Sense(0x05, 0x24, 0x00); // one WRITE has one block size: it may not run from the data track into the audio
        }
        if (leadIn && lba + count > SaoAudioLayout.FirstWritableLba)
        {
            return Sense(0x05, 0x24, 0x00); // one WRITE may not cross from the lead-in into the program area
        }
        if (data.Length != count * blockSize)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (!leadIn && lba + count > _cue.LeadOutLba)
        {
            return Sense(0x05, 0x21, 0x00);
        }

        if (BufferFullEveryNWrites > 0 && ++_writesSinceBufferFull >= BufferFullEveryNWrites)
        {
            _writesSinceBufferFull = 0;
            WriteCommandCount--;
            return Sense(0x02, 0x04, 0x08);
        }
        if (WriteErrorAtLba is int bad && bad >= lba && bad < lba + count)
        {
            return Sense(0x03, 0x0C, 0x00);
        }

        if (CaptureWrites && dataTrack)
        {
            // Mode 1 (data form 10h): 2,048 bytes/sector; Mode 2 XA (data form 20h): 2,336 bytes/sector.
            int payloadSize = _cue.DataBlockSize;
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> sector = data.Slice(i * payloadSize, payloadSize);
                byte[] framed = _cue.DataMode == SaoDataMode.Mode2Xa
                    ? CdBurner.Core.Images.RawSectorCodec.Convert2336To2352Mode2Xa(sector, lba + i)
                    : CdBurner.Core.Images.RawSectorCodec.Convert2048To2352Mode1(sector, lba + i);
                ProgramAreaWritten.Write(framed);
            }
        }
        else if (CaptureWrites)
        {
            (leadIn ? LeadInWritten : ProgramAreaWritten).Write(data);
        }
        _nextLba = lba + count;
        return Good((uint)data.Length);
    }

    /// <summary>
    /// READ CD of a mixed-mode CD's data track: Mode 1 or Mode 2 XA sectors, with no read offset (they carry their own
    /// address). User data only (main channel 10h) gives 2,048 bytes a sector (Mode 2 Form 2 refused with 5/64/00);
    /// 38h gives 2,336 bytes on Mode 2 (5/24/00 on Mode 1); F8h gives the whole 2,352-byte sector. Read as CD-DA
    /// (sector type 1), with a mismatched sector type, or across into the audio, they are refused with 5/64/00.
    /// </summary>
    /// <param name="rawSector">Sector i of the read as recorded: 2,352 bytes with sync and header.</param>
    private bool HasReadErrorInRange(int lba, int count)
    {
        if (ReadErrorAtLba is int bad && bad >= lba && bad < lba + count)
        {
            return true;
        }
        if (ReadErrorLbas.Count > 0)
        {
            for (int i = 0; i < count; i++)
            {
                if (ReadErrorLbas.Contains(lba + i))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>True when the read covers a <see cref="TransientReadErrorLbas"/> sector with failures left; uses one up.</summary>
    private bool ConsumeTransientReadError(int lba, int count)
    {
        bool failed = false;
        foreach (var (bad, left) in TransientReadErrorLbas.ToArray())
        {
            if (left > 0 && bad >= lba && bad < lba + count)
            {
                TransientReadErrorLbas[bad] = left - 1;
                failed = true;
            }
        }
        return failed;
    }

    private bool HasCorruptedRawInRange(int lba, int count)
    {
        if (CorruptedRawSectors.Count == 0)
        {
            return false;
        }
        for (int i = 0; i < count; i++)
        {
            if (CorruptedRawSectors.ContainsKey(lba + i))
            {
                return true;
            }
        }
        return false;
    }

    private bool HasReadDifferenceAt(int lba) =>
        ReadBackDifferenceAtLba == lba || ReadBackDifferenceLbas.Contains(lba);

    /// <summary>
    /// Shared data-sector path for READ CD of a Mode 1 or Mode 2 track: rejects sector-type mismatches (e.g. Mode 1 read
    /// with sectorType 3, or any data read as CD-DA sectorType 1), extracts user payload (2048 bytes, or 2336 for Mode 2)
    /// when requested, and enforces the drive's read error and difference simulation.
    /// </summary>
    private ScsiExecutionResult ReadDataSectors(int lba, int count, int sectorType, int c2Bytes, byte mainChannel, Span<byte> data,
        Func<int, byte[]> rawSector)
    {
        if (sectorType == 1 || sectorType > 5)
        {
            return Sense(0x05, 0x64, 0x00);
        }
        if (HasReadErrorInRange(lba, count))
        {
            return Sense(0x03, 0x11, 0x00);
        }
        bool hasCorruptedRaw = HasCorruptedRawInRange(lba, count);
        if (hasCorruptedRaw && !ModePage01RawDamagedReturnEnabled)
        {
            return Sense(0x03, 0x11, 0x00);
        }

        byte mainBits = (byte)(mainChannel & 0xF8);
        int payloadSize = mainBits switch
        {
            0x10 => 2048,
            0x38 => 2336,
            0xF8 => 2352,
            _ => -1
        };
        if (payloadSize < 0)
        {
            return Sense(0x05, 0x24, 0x00);
        }

        int size = payloadSize + c2Bytes;
        if (count < 0 || data.Length < (long)count * size)
        {
            return Sense(0x05, 0x24, 0x00);
        }

        var destination = data.Slice(0, count * size);
        destination.Clear();
        for (int i = 0; i < count; i++)
        {
            if (mainBits == 0xF8 && StaleRawReadCache.TryGetValue(lba + i, out byte[]? cachedRaw) && cachedRaw.Length >= 2352)
            {
                cachedRaw.AsSpan(0, 2352).CopyTo(destination.Slice(i * size));
                continue;
            }

            ReadOnlySpan<byte> raw = rawSector(i);
            byte mode = raw[15];
            bool form2 = mode == 2 && (raw[18] & 0x20) != 0;
            bool sectorTypeMismatch =
                (sectorType == 2 && mode != 1) ||
                (sectorType == 3 && mode != 2) ||
                (sectorType == 4 && !(mode == 2 && !form2)) ||
                (sectorType == 5 && !(mode == 2 && form2));
            if (sectorTypeMismatch)
            {
                return Sense(0x05, 0x64, 0x00);
            }

            if (mainBits == 0x10)
            {
                if (form2)
                {
                    return Sense(0x05, 0x64, 0x00);
                }
                raw.Slice(mode == 2 ? 24 : 16, 2048).CopyTo(destination.Slice(i * size));
            }
            else if (mainBits == 0x38)
            {
                if (mode != 2)
                {
                    return Sense(0x05, 0x24, 0x00);
                }
                raw.Slice(16, 2336).CopyTo(destination.Slice(i * size));
            }
            else
            {
                raw.CopyTo(destination.Slice(i * size));
            }
            if (HasReadDifferenceAt(lba + i))
            {
                destination[i * size + Math.Min(100, payloadSize - 1)] ^= 0x01;
            }
            if (StaleRawReadCache.Count > 0 && ++_rawCacheMissesSinceFill >= ReadCacheCapacitySectors)
            {
                StaleRawReadCache.Clear();
                _rawCacheMissesSinceFill = 0;
            }
        }
        if (c2Bytes > 0)
        {
            C2ReadCommands++;
        }
        if (hasCorruptedRaw && (_modePage01[2] & ModePage01Parameters.FlagPer) != 0)
        {
            return ScsiExecutionResult.CheckCondition(0x02, (uint)(count * size), CreateSenseBytes(0x03, 0x11, 0x00));
        }
        return Good((uint)(count * size));
    }

    private ScsiExecutionResult ReadCdTimed(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        var result = ReadCd(cdb, data);
        if (TimingModel is not { } timing)
        {
            return result;
        }

        if (!result.IsSuccess)
        {
            SimulatedClockMicroseconds += timing.SeekBaseMicroseconds;
            return result;
        }

        int lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
        int count = Math.Max(1, (cdb[6] << 16) | (cdb[7] << 8) | cdb[8]);
        if (lba >= _timingCacheStart && lba + count <= _timingCacheEnd)
        {
            SimulatedClockMicroseconds += timing.CacheHitMicroseconds;
            return result;
        }

        if (_timingRandom is null || !ReferenceEquals(_timingRandomOwner, timing))
        {
            _timingRandom = new Random(timing.RandomSeed);
            _timingRandomOwner = timing;
        }

        double seekUs = timing.SeekBaseMicroseconds + (timing.SeekPerSectorMicroseconds * Math.Abs(lba - _timingHeadLba));
        double readyUs = SimulatedClockMicroseconds + seekUs;
        double period = timing.RotationPeriodMicroseconds;

        static double Mod1(double v) => v - Math.Floor(v);
        double targetPhase = Mod1(timing.InitialPhaseTurns + timing.SpiralTurnsAt(lba));
        double readyPhase = Mod1(readyUs / period);
        double deltaPhase = targetPhase - readyPhase;
        if (deltaPhase <= 1e-9)
        {
            deltaPhase += 1.0;
        }

        double arrivalUs = readyUs + (deltaPhase * period);
        if (timing.UnsteadyCycleFraction > 0.0 && _timingRandom.NextDouble() < timing.UnsteadyCycleFraction)
        {
            arrivalUs += 0.06 * period;
        }

        if (timing.JitterStdDevMicroseconds > 0.0)
        {
            double u1 = Math.Max(1e-12, 1.0 - _timingRandom.NextDouble());
            double u2 = _timingRandom.NextDouble();
            double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            arrivalUs += z * timing.JitterStdDevMicroseconds;
        }

        SimulatedClockMicroseconds = Math.Max(SimulatedClockMicroseconds + 100.0, arrivalUs);
        _timingHeadLba = lba;
        _timingCacheStart = lba;
        _timingCacheEnd = lba + Math.Max(0, timing.CacheAheadSectors);
        return result;
    }

    /// <summary>
    /// READ CD of CD-DA user data. Unrecorded sectors cannot be read (5/21/00 here; real drives vary), and neither
    /// can anything from the lead-out on.
    /// </summary>
    private ScsiExecutionResult ReadCd(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        int lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
        int count = (cdb[6] << 16) | (cdb[7] << 8) | cdb[8];
        bool withMain = (cdb[9] & 0xF8) != 0;
        int errorFlags = (cdb[9] >> 1) & 0x03; // byte 9 bits 2-1: 01b = 294-byte C2, 10b = 296-byte C2 + block error
        if (errorFlags == 3)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        bool withC2 = errorFlags != 0;
        byte subChannel = (byte)(cdb[10] & 0x07);
        if (withC2)
        {
            if (RejectsC2Pointers ||
                (!FailsMultiSector294C2Reads && C2Mode == SimulatedC2Mode.Mode294 && errorFlags != 1) ||
                (!FailsMultiSector294C2Reads && C2Mode != SimulatedC2Mode.Mode294 && errorFlags != 2))
            {
                return Sense(0x05, 0x24, 0x00);
            }

            if (FailsMultiSector294C2Reads && errorFlags == 1 && count > 1 &&
                !(lba >= _c2CacheStart && (long)lba + count <= _c2CacheEnd))
            {
                FailedMultiSector294C2Reads++;
                _c2CacheStart = _c2CacheEnd = int.MinValue; // the real drive was slow to read anything after this
                return Sense(0x03, 0x11, 0x05);
            }
        }
        SimulatedC2Mode c2Layout = errorFlags == 1
            ? SimulatedC2Mode.Mode294
            : (C2Mode == SimulatedC2Mode.Mode294 ? SimulatedC2Mode.Mode296PioneerFooter : C2Mode);
        if (subChannel != 0 && (RejectsReadCdSubChannel || subChannel != MmcCommandBuilder.ReadCdSubChannelFormattedQ))
        {
            return Sense(0x05, 0x24, 0x00);
        }

        int mainBytes = withMain ? 2352 : 0;
        int c2Bytes = errorFlags switch { 1 => 294, 2 => 296, _ => 0 };
        int qBytes = subChannel == MmcCommandBuilder.ReadCdSubChannelFormattedQ ? 16 : 0;
        int stride = mainBytes + c2Bytes + qBytes;
        if (stride == 0)
        {
            return Sense(0x05, 0x24, 0x00);
        }

        int sectorType = (cdb[1] >> 2) & 0x07; // 0 any, 1 CD-DA, 2 Mode 1, 3 Mode 2, 4 Form 1, 5 Form 2
        ReadCdLog.Add((lba, count, (byte)sectorType, cdb[9]));
        if (Recorded && lba >= 0 && count > 0 && lba < _recordedDataEndLba)
        {
            ReadOnlySpan<byte> program = ProgramAreaWritten.GetBuffer().AsSpan(0, (int)ProgramAreaWritten.Length);
            if ((long)lba + count > _recordedDataEndLba)
            {
                return Sense(0x05, 0x64, 0x00);
            }
            long byteOffset = (long)(lba + 150) * 2352;
            long byteCount = (long)count * 2352;
            if (byteOffset < 0 || byteOffset + byteCount > program.Length)
            {
                return Sense(0x05, 0x21, 0x00);
            }
            byte[] programCopy = program.Slice((int)byteOffset, (int)byteCount).ToArray();
            return ReadDataSectors(lba, count, sectorType, c2Bytes, cdb[9], data, i =>
                CorruptedRawSectors.TryGetValue(lba + i, out byte[]? corrupted)
                    ? corrupted
                    : programCopy.AsSpan(i * 2352, 2352).ToArray());
        }
        if (Recorded && count > 0 && FindDataSession(lba) is { } session)
        {
            // A Track-at-Once data session (Mode 1, or Mode 2 Form 1 in a CD-ROM XA session): the drive returns each
            // sector as it was recorded, with sync, header (and sub-header) and EDC/ECC. A read past the track fails.
            if ((long)lba + count > session.TrackStartLba + session.TrackSectors || !TryFindRecorded(lba, count, out byte[]? user, out int at))
            {
                return Sense(0x05, 0x21, 0x00);
            }
            byte[]? sub = session.SubHeader;
            return ReadDataSectors(lba, count, sectorType, c2Bytes, cdb[9], data, i =>
            {
                if (CorruptedRawSectors.TryGetValue(lba + i, out byte[]? corrupted))
                {
                    return corrupted;
                }
                var block = user.AsSpan(at + i * 2048, 2048);
                return session.DataMode == 2
                    ? CdBurner.Core.Images.RawSectorCodec.Convert2048To2352Mode2Xa(block, lba + i, sub![0], sub[1], sub[2], sub[3])
                    : CdBurner.Core.Images.RawSectorCodec.Convert2048To2352Mode1(block, lba + i);
            });
        }
        if (count > 0 && lba >= 0 && !IsDvd && !IsBluRay && _recordedTracks.Count == 0 &&
            DataDiscImage is { } directImage && (long)(lba + count) * 2048 <= directImage.Length)
        {
            return ReadDataSectors(lba, count, sectorType, c2Bytes, cdb[9], data, i =>
                CorruptedRawSectors.TryGetValue(lba + i, out byte[]? corrupted)
                    ? corrupted
                    : CdBurner.Core.Images.RawSectorCodec.Convert2048To2352Mode1(directImage.AsSpan((lba + i) * 2048, 2048), lba + i));
        }
        if (sectorType is >= 2 and <= 5)
        {
            return Sense(0x05, 0x64, 0x00); // illegal mode for this track: audio read as Mode 1/Mode 2
        }
        if (!Recorded || lba < 0 || count <= 0 || data.Length < (long)count * stride || (long)lba + count > RecordedLeadOutLba)
        {
            return Sense(0x05, 0x21, 0x00);
        }
        if (HasReadErrorInRange(lba, count))
        {
            return Sense(0x03, 0x11, 0x00);
        }
        if (withC2)
        {
            C2ReadCommands++;
        }
        if (qBytes == 16)
        {
            SubChannelReadCdCommands++;
        }
        _lastReadAudioLba = lba + count - 1;
        if (!(errorFlags == 1 && count > 1))
        {
            // Reads the drive serves from the disc fill its read-ahead; a 294-byte burst answered from that cache does not.
            _c2CacheStart = lba;
            _c2CacheEnd = lba + count + Math.Max(0, C2BurstReadAheadSectors);
        }

        Span<byte> audio = Span<byte>.Empty;
        if (withMain)
        {
            // The program area was captured from LBA -150. Sample i read back is sample i - offset as written.
            ReadOnlySpan<byte> program = WriteOffsetSamples == 0
                ? ProgramAreaWritten.GetBuffer().AsSpan(0, (int)ProgramAreaWritten.Length)
                : OnDiscCached();
            int n = count * 2352;
            long audioStart = _recordedDataEndLba > SaoAudioLayout.FirstWritableLba
                ? (long)(_recordedDataEndLba - SaoAudioLayout.FirstWritableLba) * 2352
                : 0;
            long source = (long)(lba + 150) * 2352 - (long)ReadOffsetSamples * 4;
            audio = new byte[n];
            long from = Math.Max(source, audioStart);
            long to = Math.Min(source + n, program.Length);
            if (to > from)
            {
                program.Slice((int)from, (int)(to - from)).CopyTo(audio.Slice((int)(from - source)));
            }

            for (int i = 0; i < count; i++)
            {
                if (HasReadDifferenceAt(lba + i))
                {
                    audio[i * 2352 + 100] ^= 0x01; // written wrong: same every time, no C2 error
                }
            }
        }

        Span<byte> destination = data.Slice(0, count * stride);
        destination.Clear();
        for (int i = 0; i < count; i++)
        {
            if (withMain)
            {
                bool misread = false;
                if (MarginalLbas.Contains(lba + i))
                {
                    int reads = _marginalReads.GetValueOrDefault(lba + i) + 1;
                    _marginalReads[lba + i] = reads;
                    if (reads <= MarginalBadReads)
                    {
                        audio[i * 2352 + 200] ^= 0x10; // interpolated, still reported GOOD
                        misread = true;
                    }
                }

                if (StaleRawReadCache.TryGetValue(lba + i, out byte[]? cachedRaw) && cachedRaw.Length >= 2352)
                {
                    cachedRaw.AsSpan(0, 2352).CopyTo(destination.Slice(i * stride));
                }
                else
                {
                    audio.Slice(i * 2352, 2352).CopyTo(destination.Slice(i * stride));
                    if (StaleRawReadCache.Count > 0 && ++_rawCacheMissesSinceFill >= ReadCacheCapacitySectors)
                    {
                        StaleRawReadCache.Clear();
                        _rawCacheMissesSinceFill = 0;
                    }
                }
                if (withC2 && misread)
                {
                    int c2Offset = i * stride + mainBytes;
                    const int bitmapIndex = 200 / 8;
                    const byte errorBit = 0x80; // the byte the drive could not correct
                    switch (c2Layout)
                    {
                        case SimulatedC2Mode.Mode294:
                            destination[c2Offset + bitmapIndex] = errorBit;
                            break;
                        case SimulatedC2Mode.Mode296Header:
                            destination[c2Offset] = errorBit;
                            destination[c2Offset + 2 + bitmapIndex] = errorBit;
                            break;
                        case SimulatedC2Mode.Mode296PioneerFooter:
                            destination[c2Offset + bitmapIndex] = errorBit;
                            destination[c2Offset + 294] = errorBit;
                            break;
                    }
                }
            }

            if (qBytes == 16)
            {
                WriteFormattedQ(lba + i, destination.Slice(i * stride + mainBytes + c2Bytes, 16));
            }
        }
        return Good((uint)(count * stride));
    }

    /// <summary>
    /// READ (10) of a data disc (<see cref="DataDiscImage"/>). Without FUA, sectors held in
    /// <see cref="StaleReadCache"/> come from there instead of the disc.
    /// </summary>
    private ScsiExecutionResult Read10(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        int lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
        int count = (cdb[7] << 8) | cdb[8];
        bool fua = (cdb[1] & MmcCommandBuilder.Read10ForceUnitAccess) != 0;
        Read10Log.Add((lba, count, fua));

        if (fua && RejectsFua)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (_ramFormatPollsLeft > 0)
        {
            return RamFormatInProgress(countPoll: false);
        }
        byte[]? image = DataDiscImage;
        if (image == null && IsDvd && DiscStatus == 2)
        {
            return Sense(0x03, 0x11, 0x00); // the simulated closed disc after a test write: nothing to read
        }
        if (_audioSessionTracks > 0 && lba >= 0 && lba < _audioSessionLeadOutLba && !TryFindRecorded(lba, Math.Max(count, 1), out _, out _))
        {
            return Sense(0x05, 0x64, 0x00); // audio of a CD-Extra first session: illegal mode for this track
        }
        // A later session lies past an unrecorded gap; a read that touches the gap fails like an unwritten sector.
        if (lba < 0 || count == 0 || data.Length < count * 2048 || !TryFindRecorded(lba, count, out image, out int imageOffset))
        {
            return Sense(0x05, 0x21, 0x00);
        }
        if (HasReadErrorInRange(lba, count) || HasCorruptedRawInRange(lba, count) || ConsumeTransientReadError(lba, count))
        {
            return Sense(0x03, 0x11, 0x00);
        }

        for (int i = 0; i < count; i++)
        {
            Span<byte> destination = data.Slice(i * 2048, 2048);
            if (!fua && StaleReadCache.TryGetValue(lba + i, out byte[]? cached))
            {
                cached.AsSpan(0, 2048).CopyTo(destination);
                continue;
            }

            image.AsSpan(imageOffset + i * 2048, 2048).CopyTo(destination);
            if (HasReadDifferenceAt(lba + i))
            {
                destination[100] ^= 0x01;
            }
            if (!fua && StaleReadCache.Count > 0 && ++_cacheMissesSinceFill >= ReadCacheCapacitySectors)
            {
                StaleReadCache.Clear();
                _cacheMissesSinceFill = 0;
            }
        }
        return Good((uint)(count * 2048));
    }

    /// <summary>READ TOC/PMA/ATIP: format 0 (track list), format 2 (full TOC, Session-at-Once discs) and format 5 (CD-Text) of a recorded disc.</summary>
    private ScsiExecutionResult ReadToc(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (!Recorded)
        {
            return Sense(0x05, 0x24, 0x00);
        }

        int format = cdb[2] & 0x0F;
        if (format == 0x00)
        {
            byte[] r = new byte[4 + 8 * (_recordedTracks.Count + 1)];
            BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)(r.Length - 2));
            r[2] = _recordedTracks[0].TrackNumber;
            r[3] = _recordedTracks[^1].TrackNumber;
            for (int i = 0; i <= _recordedTracks.Count; i++)
            {
                bool leadOut = i == _recordedTracks.Count;
                var entry = r.AsSpan(4 + 8 * i, 8);
                int control = leadOut || DropsControlBits ? 0 : _recordedTracks[i].CueControl >> 4;
                entry[1] = (byte)(0x10 | control); // ADR 1, then the control bits
                entry[2] = leadOut ? SaoCueSheetBuilder.LeadOutTrackNumber : _recordedTracks[i].TrackNumber;
                int lba = leadOut
                    ? (WrongDataToc ? Math.Max(0, _recordedTracks[^1].Index01Lba) : RecordedLeadOutLba)
                    : _recordedTracks[i].Index01Lba + ((ShiftsTrackStartsInToc && i > 0) || WrongDataToc ? 1 : 0);
                BinaryPrimitives.WriteInt32BigEndian(entry.Slice(4, 4), lba);
            }
            return CopyOut(r, data);
        }

        if (format == 0x02 && (RecordedCueSheet != null || _dataSessions.Count > 0))
        {
            return CopyOut(BuildFullToc(), data);
        }

        if (format == 0x05)
        {
            byte[] packs = _recordedCdText && !LosesCdText ? DecodeLeadInPacks() : [];
            byte[] r = new byte[4 + packs.Length];
            BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)(r.Length - 2));
            packs.CopyTo(r, 4);
            return CopyOut(r, data);
        }

        return Sense(0x05, 0x24, 0x00);
    }

    /// <summary>
    /// READ TOC format 2 (full TOC) of a Session-at-Once disc: 11-byte descriptors (session, ADR/control, TNO 0, POINT,
    /// Min, Sec, Frame, Zero, PMIN, PSEC, PFRAME; MMC-3 Table 237), all times as binary absolute MSF. Points A0h/A1h
    /// give the first and last track (PSEC of A0h is the disc type, 00h CD-DA/CD-ROM), A2h the lead-out, 01h-99h the
    /// tracks. A disc left open for another session also carries the ADR 5 pointers of the first session's lead-in
    /// (Orange Book Part II; MMC-3 Table 238): B0h with Min/Sec/Frame = start of the next possible program area (the
    /// next session's first pre-gap), Zero = number of ADR 5 pointers, PMIN/PSEC/PFRAME = the latest possible start
    /// of the outermost lead-out (ATIP); C0h with PMIN/PSEC/PFRAME = start of the first lead-in (ATIP). The ATIP
    /// recording power fields of C0h (Min, Sec, Frame) are not simulated and read as zero.
    /// </summary>
    private byte[] BuildFullToc()
    {
        var entries = new List<byte[]>();
        // With data sessions after it (CD-Extra), the Session-at-Once session holds only the first tracks.
        var sessionOne = _dataSessions.Count > 0 ? _recordedTracks.Take(_audioSessionTracks).ToList() : _recordedTracks;
        int sessionOneLeadOut = _dataSessions.Count > 0 ? _audioSessionLeadOutLba : RecordedLeadOutLba;
        static byte[] Entry(byte session, byte adrControl, byte point, Msf time, byte zero, Msf p) =>
            [session, adrControl, 0, point, time.Minute, time.Second, time.Frame, zero, p.Minute, p.Second, p.Frame];

        // A disc written as data from the start has no audio session before its data sessions.
        if (sessionOne.Count > 0)
        {
            byte firstControl = (byte)(DropsControlBits ? 0 : sessionOne[0].CueControl >> 4);
            byte lastControl = (byte)(DropsControlBits ? 0 : sessionOne[^1].CueControl >> 4);
            entries.Add(Entry(1, (byte)(0x10 | firstControl), 0xA0, default, 0, new Msf(sessionOne[0].TrackNumber, _recordedSessionFormat, 0)));
            entries.Add(Entry(1, (byte)(0x10 | lastControl), 0xA1, default, 0, new Msf(sessionOne[^1].TrackNumber, 0, 0)));
            entries.Add(Entry(1, (byte)(0x10 | lastControl), 0xA2, default, 0, Msf.FromLba(sessionOneLeadOut)));
            foreach (var t in sessionOne)
            {
                byte control = (byte)(DropsControlBits ? 0 : t.CueControl >> 4);
                entries.Add(Entry(1, (byte)(0x10 | control), t.TrackNumber, default, 0, Msf.FromLba(t.Index01Lba)));
            }
            int? afterSessionOne = _dataSessions.Count > 0 ? _dataSessions[0].TrackStartLba : DiscStatus == 1 ? NextSessionAddress : null;
            if (afterSessionOne is int next)
            {
                const byte modeFivePointers = 2; // B0h and C0h
                entries.Add(Entry(1, (byte)(0x50 | firstControl), 0xB0, Msf.FromLba(next - 150), modeFivePointers, LastLeadOutStart));
                entries.Add(Entry(1, (byte)(0x50 | firstControl), 0xC0, default, 0, LeadInStart));
            }
        }

        // Each later session's lead-in (Orange Book Part II; MMC-3 Table 237): A0h with the session format of that
        // session in PSEC (00h CD-ROM, 20h CD-ROM XA), A1h, A2h, its one data track, and B0h while another session
        // follows or may follow. C0h is only in the first lead-in.
        for (int k = 0; k < _dataSessions.Count; k++)
        {
            var d = _dataSessions[k];
            byte session = (byte)(SessionsBeforeData + k + 1);
            byte track = (byte)(_audioSessionTracks + k + 1);
            byte control = (byte)(DropsControlBits ? 0 : 0x04);
            entries.Add(Entry(session, (byte)(0x10 | control), 0xA0, default, 0, new Msf(track, d.SessionFormat, 0)));
            entries.Add(Entry(session, (byte)(0x10 | control), 0xA1, default, 0, new Msf(track, 0, 0)));
            entries.Add(Entry(session, (byte)(0x10 | control), 0xA2, default, 0, Msf.FromLba(d.LeadOutLba)));
            entries.Add(Entry(session, (byte)(0x10 | control), track, default, 0, Msf.FromLba(d.TrackStartLba)));
            int? following = k + 1 < _dataSessions.Count ? _dataSessions[k + 1].TrackStartLba : DiscStatus == 1 ? NextSessionAddress : null;
            if (following is int start)
            {
                entries.Add(Entry(session, (byte)(0x50 | control), 0xB0, Msf.FromLba(start - 150), 1, LastLeadOutStart));
            }
        }

        byte[] r = new byte[4 + 11 * entries.Count];
        BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)(r.Length - 2));
        r[2] = 1; // first complete session
        r[3] = (byte)Math.Max(1, SessionsBeforeData + _dataSessions.Count); // last complete session
        for (int i = 0; i < entries.Count; i++)
        {
            entries[i].CopyTo(r, 4 + 11 * i);
        }
        return r;
    }

    /// <summary>
    /// Recovers the CD-Text packs from the R-W sub-channel bytes that were written to the lead-in, the way a drive
    /// reads them: sector by sector until the first pack comes round again.
    /// </summary>
    private byte[] DecodeLeadInPacks()
    {
        ReadOnlySpan<byte> leadIn = LeadInWritten.GetBuffer().AsSpan(0, (int)LeadInWritten.Length);
        var packs = new List<byte>();
        Span<byte> group = stackalloc byte[72];
        for (int sector = 0; (sector + 1) * 96 <= leadIn.Length; sector++)
        {
            CdTextLeadInEncoder.GatherFromRw(leadIn.Slice(sector * 96, 96), group);
            for (int p = 0; p < 4; p++)
            {
                var pack = group.Slice(p * 18, 18);
                if (packs.Count >= 18 && pack.Slice(0, 4).SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(packs).Slice(0, 4)))
                {
                    return packs.ToArray();
                }
                packs.AddRange(pack);
            }
        }
        return packs.ToArray();
    }

    private readonly record struct ResolvedSubChannelPos(
        byte Ctl,
        byte TrackNumber,
        byte IndexNumber,
        int Index01Lba,
        Msf Rel,
        Msf Abs,
        bool HasCatalog,
        bool TrackHasIsrc,
        bool NearBoundary);

    private static Msf MsfFromFrames(int frames)
    {
        int clamped = Math.Max(0, frames);
        return new Msf(
            (byte)(clamped / (60 * Msf.FramesPerSecond)),
            (byte)((clamped / Msf.FramesPerSecond) % 60),
            (byte)(clamped % Msf.FramesPerSecond));
    }

    private ResolvedSubChannelPos ResolveSubChannelPosition(int lba)
    {
        var entries = new List<(byte TrackNumber, byte IndexNumber, byte Ctl, int EntryLba)>();
        var index01ByTrack = new Dictionary<byte, int>();
        var boundaryLbas = new List<int>();
        var isrcTracks = new HashSet<byte>();
        bool hasCatalog = false;

        if (RecordedCueSheet is { Length: >= 8 } sheet)
        {
            for (int i = 0; i + 8 <= sheet.Length; i += 8)
            {
                byte adr = (byte)(sheet[i] & 0x0F);
                if (adr == 0x02)
                {
                    hasCatalog = true;
                    continue;
                }
                if (adr == 0x03)
                {
                    if (sheet[i + 1] is >= 1 and <= 99)
                    {
                        isrcTracks.Add(sheet[i + 1]);
                    }
                    continue;
                }
                if (adr != 0x01)
                {
                    continue;
                }

                byte tno = sheet[i + 1];
                byte idx = sheet[i + 2];
                if (tno is >= 1 and <= 99 && idx is 0 or 1)
                {
                    byte ctl = (byte)(DropsControlBits ? (sheet[i] & 0x40) : (sheet[i] & 0xF0));
                    int entryLba = new Msf(sheet[i + 5], sheet[i + 6], sheet[i + 7]).ToLba();
                    entries.Add((tno, idx, ctl, entryLba));
                    boundaryLbas.Add(entryLba);
                    if (idx == 1)
                    {
                        index01ByTrack[tno] = entryLba;
                    }
                }
            }
        }
        else
        {
            foreach (var trk in _recordedTracks)
            {
                byte ctl = (byte)(DropsControlBits ? (trk.CueControl & 0x40) : (trk.CueControl & 0xF0));
                if (trk.TrackNumber == 1 && trk.Index01Lba > SaoAudioLayout.FirstWritableLba)
                {
                    entries.Add((1, 0, ctl, SaoAudioLayout.FirstWritableLba));
                    boundaryLbas.Add(SaoAudioLayout.FirstWritableLba);
                }
                entries.Add((trk.TrackNumber, 1, ctl, trk.Index01Lba));
                boundaryLbas.Add(trk.Index01Lba);
                index01ByTrack[trk.TrackNumber] = trk.Index01Lba;
            }
        }

        (byte tno, byte idx, byte ctl, int entryLba) selected = entries.Count > 0
            ? entries[0]
            : (_recordedTracks.Count > 0
                ? (_recordedTracks[0].TrackNumber, (byte)0, (byte)(DropsControlBits ? (_recordedTracks[0].CueControl & 0x40) : (_recordedTracks[0].CueControl & 0xF0)), SaoAudioLayout.FirstWritableLba)
                : ((byte)1, (byte)1, (byte)0, 0));

        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].EntryLba <= lba)
            {
                selected = entries[i];
            }
            else
            {
                break;
            }
        }

        int index01Lba = index01ByTrack.TryGetValue(selected.tno, out int idx01)
            ? idx01
            : (_recordedTracks.Count > 0 ? _recordedTracks[0].Index01Lba : 0);
        int relFrames = selected.idx == 0 ? Math.Max(0, index01Lba - lba) : Math.Max(0, lba - index01Lba);
        bool nearBoundary = false;
        for (int i = 0; i < boundaryLbas.Count; i++)
        {
            if (Math.Abs(lba - boundaryLbas[i]) < 4)
            {
                nearBoundary = true;
                break;
            }
        }

        return new ResolvedSubChannelPos(
            selected.ctl,
            selected.tno,
            selected.idx,
            index01Lba,
            MsfFromFrames(relFrames),
            Msf.FromLba(lba),
            hasCatalog,
            isrcTracks.Contains(selected.tno),
            nearBoundary);
    }

    private void WriteFormattedQ(int lba, Span<byte> q16)
    {
        q16.Clear();
        var pos = ResolveSubChannelPosition(lba);

        if (NonPositionSubChannelLbas.Contains(lba))
        {
            q16[0] = (byte)(pos.Ctl | ((lba & 1) == 1 ? 0x03 : 0x02));
            return;
        }

        if (!LosesCatalogAndIsrc && !pos.NearBoundary)
        {
            if (pos.HasCatalog && lba % 100 == 50)
            {
                q16[0] = (byte)(pos.Ctl | 0x02);
                return;
            }

            if (pos.TrackHasIsrc && lba % 100 == 75)
            {
                q16[0] = (byte)(pos.Ctl | 0x03);
                return;
            }
        }

        byte Encode(byte v) => ReturnsBcdInReadCdSubChannel && v < 100
            ? (byte)(((v / 10) << 4) | (v % 10))
            : v;

        q16[0] = (byte)(pos.Ctl | 0x01);
        q16[1] = Encode(pos.TrackNumber);
        q16[2] = Encode(pos.IndexNumber);
        q16[3] = Encode(pos.Rel.Minute);
        q16[4] = Encode(pos.Rel.Second);
        q16[5] = Encode(pos.Rel.Frame);
        q16[7] = Encode(pos.Abs.Minute);
        q16[8] = Encode(pos.Abs.Second);
        q16[9] = Encode(pos.Abs.Frame);
        q16[15] = pos.IndexNumber == 0 ? (byte)0x80 : (byte)0x00;
    }

    /// <summary>
    /// READ SUB-CHANNEL formats 1 (current position), 2 (catalog number), and 3 (ISRC): answered from the cue sheet
    /// of the recorded disc, the way a drive answers from the Q sub-channel it wrote.
    /// </summary>
    private ScsiExecutionResult ReadSubChannel(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (RejectsReadSubChannel)
        {
            return Sense(0x05, 0x20, 0x00);
        }
        if (!Recorded)
        {
            return Sense(0x05, 0x64, 0x00); // illegal mode for this track: nothing recorded
        }

        byte format = cdb[3];
        byte track = cdb[6];
        if (format == MmcCommandBuilder.SubChannelFormatCurrentPosition)
        {
            var pos = ResolveSubChannelPosition(_lastReadAudioLba);
            bool msf = (cdb[1] & 0x02) != 0;
            byte[] posResp = new byte[16];
            posResp[1] = 0x15;
            posResp[3] = 12;
            posResp[4] = MmcCommandBuilder.SubChannelFormatCurrentPosition;
            posResp[5] = (byte)(0x10 | ((pos.Ctl >> 4) & 0x0F));
            posResp[6] = pos.TrackNumber;
            posResp[7] = pos.IndexNumber;
            if (msf)
            {
                posResp[9] = pos.Abs.Minute;
                posResp[10] = pos.Abs.Second;
                posResp[11] = pos.Abs.Frame;
                posResp[13] = pos.Rel.Minute;
                posResp[14] = pos.Rel.Second;
                posResp[15] = pos.Rel.Frame;
            }
            else
            {
                BinaryPrimitives.WriteInt32BigEndian(posResp.AsSpan(8, 4), _lastReadAudioLba);
                BinaryPrimitives.WriteInt32BigEndian(posResp.AsSpan(12, 4), _lastReadAudioLba - pos.Index01Lba);
            }
            return CopyOut(posResp, data);
        }

        if (RecordedCueSheet is not { } sheet)
        {
            return Sense(0x05, 0x64, 0x00); // illegal mode for this track: nothing recorded
        }

        if (format is not (0x02 or 0x03))
        {
            return Sense(0x05, 0x24, 0x00);
        }

        string code = string.Empty;
        for (int i = 0; i + 16 <= sheet.Length; i += 8)
        {
            int adr = sheet[i] & 0x0F;
            if (format == 0x02 && adr == 0x02 && (sheet[i + 8] & 0x0F) == 0x02)
            {
                code = System.Text.Encoding.ASCII.GetString(sheet, i + 1, 7) + System.Text.Encoding.ASCII.GetString(sheet, i + 9, 6);
                break;
            }
            if (format == 0x03 && adr == 0x03 && sheet[i + 1] == track && (sheet[i + 8] & 0x0F) == 0x03)
            {
                code = System.Text.Encoding.ASCII.GetString(sheet, i + 2, 6) + System.Text.Encoding.ASCII.GetString(sheet, i + 10, 6);
                break;
            }
        }

        if (LosesCatalogAndIsrc)
        {
            code = string.Empty;
        }
        if (format == 0x03 && ChangesIsrcOfTrack == track && code.Length == 12)
        {
            code = code[..11] + (code[11] == '9' ? '0' : '9');
        }

        byte[] response = new byte[24];
        response[1] = 0x15; // audio status: no current status to return
        response[3] = 20;
        response[4] = format;
        if (format == 0x03)
        {
            response[5] = 0x10; // ADR 1, no control bits
            response[6] = track;
        }
        if (code.Length > 0)
        {
            response[8] = 0x80; // MCVal / TCVal
            System.Text.Encoding.ASCII.GetBytes(code, response.AsSpan(9));
        }
        return CopyOut(response, data);
    }

    private ScsiExecutionResult SetCdSpeed(ReadOnlySpan<byte> cdb)
    {
        if (RejectsSetSpeed)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        WriteSpeedSet = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(4, 2));
        return Good(0);
    }

    private ScsiExecutionResult ReadBufferCapacity(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        ReadBufferCapacityCommands++;
        if (RejectsReadBufferCapacity)
        {
            return Sense(0x05, 0x20, 0x00);
        }

        bool block = cdb.Length > 1 && (cdb[1] & 0x01) != 0;
        byte[] r = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(r, 10);
        r[3] = block ? (byte)0x01 : (byte)0x00;

        uint totalBytes = BufferCapacityBytes > 0 ? (uint)BufferCapacityBytes : 0u;
        uint blankBytes;
        if (totalBytes == 0)
        {
            blankBytes = 0;
        }
        else if (BufferFillPercentByWriteCount != null)
        {
            double pct = Math.Clamp(BufferFillPercentByWriteCount(WriteCommandCount), 0.0, 100.0);
            blankBytes = (uint)Math.Clamp(Math.Round(totalBytes * (1.0 - pct / 100.0)), 0, totalBytes);
        }
        else if (SimulatedBufferFillPercent is double fixedPct)
        {
            double pct = Math.Clamp(fixedPct, 0.0, 100.0);
            blankBytes = (uint)Math.Clamp(Math.Round(totalBytes * (1.0 - pct / 100.0)), 0, totalBytes);
        }
        else if (BufferBlankBytesOverride is int blankOverride)
        {
            blankBytes = (uint)Math.Clamp(blankOverride, 0, totalBytes);
        }
        else
        {
            blankBytes = (uint)Math.Min(512 * 1024, totalBytes);
        }

        uint totalUnits = block ? totalBytes / 2048u : totalBytes;
        uint blankUnits = block ? blankBytes / 2048u : blankBytes;
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(4), totalUnits);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(8), blankUnits);
        return CopyOut(r, data);
    }

    private ScsiExecutionResult SynchronizeCache()
    {
        if (RejectsSynchronizeCache)
        {
            return Sense(0x03, 0x0C, 0x00);
        }
        SynchronizeCacheCount++;

        if ((_taoArmed || WritesLikeDvd) && _taoNextLba > 0 && _taoClosedSectors == 0)
        {
            // The drive empties its buffer and writes the run-out; the track is complete.
            if (_taoTestWrite)
            {
                if (ShowsSimulatedSessionAfterTestWrite)
                {
                    // The GP60NB50 shows an open session after a CD test write and a closed disc after a DVD-R
                    // Disc-At-Once one, whose sectors then fail with 3/11/00 (measured 2026-11-11).
                    DiscStatus = IsDvd && ReservedSectors > 0 ? 2 : 1;
                }
                DataTrackWritten.SetLength(0);
            }
            else if (IsDvd && ReservedSectors > 0)
            {
                // DVD-R Disc-At-Once: the drive closes the disc itself; a short track is padded to the reservation.
                RecordDataDisc(Math.Max(_taoNextLba, ReservedSectors), runOutSectors: 0, discStatus: ClosesDiscAfterWrite ? 2 : 1);
            }
            else
            {
                _taoClosedSectors = OpenTrackSectors;
                _closedLayer0Sectors = _layer0Written;
                DiscStatus = 1; // an open session until it is closed
                StoreSessionData(_taoStartLba, DataTrackWritten.ToArray()); // the recorded track reads back even before the close
            }
            ReservedSectors = 0;
            _taoNextLba = 0;
            _layer0Written = 0;
            _taoArmed = false;
            return Good(0);
        }

        if (_cue != null && _nextLba == _cue.LeadOutLba)
        {
            bool recorded = !TestWriteActive || RecordsDuringTestWrite;
            if (recorded)
            {
                // Multi-session 11b: the drive writes the lead-out and a B0h pointer and leaves the disc appendable
                // (status 1) with the next session's first track 11,400 sectors after this lead-out starts.
                bool nextSessionAllowed = (_modePage05[3] >> 6) == WriteParametersPage.MultiSessionNextAllowed && !IgnoresMultiSessionField;
                Recorded = true;
                DiscStatus = nextSessionAllowed || !ClosesDiscAfterWrite ? 1 : 2;
                NextSessionAddress = nextSessionAllowed ? NextSessionStart(1, _cue.LeadOutLba) : null;
                _recordedTracks = _cue.Tracks;
                _audioSessionTracks = _cue.Tracks.Count;
                _audioSessionLeadOutLba = _cue.LeadOutLba;
                _dataSessions.Clear();
                _recordedDataEndLba = _cue.DataEndLba;
                _recordedDataMode = _cue.DataMode;
                _recordedSessionFormat = _modePage05[8];
                _recordedCdText = _cue.CdText;
                RecordedLeadOutLba = _cue.LeadOutLba;
                RecordedCueSheet = _cue.Raw;
            }
            else if (ShowsSimulatedSessionAfterTestWrite)
            {
                DiscStatus = 1;
            }
            SessionClosed = true;
            _cue = null;
        }
        else if (_cue != null && _nextLba > _cue.FirstWriteLba)
        {
            // Stopped part way. A real write would leave a ruined CD-R; a test write leaves it blank.
            if (!TestWriteActive || RecordsDuringTestWrite)
            {
                Recorded = true;
                DiscStatus = 2;
            }
            _cue = null;
        }
        return Good(0);
    }

    private ScsiExecutionResult WriteTrackAtOnce(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> data)
    {
        int lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
        int count = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(7, 2));
        bool firstWrite = _taoNextLba == 0;
        if (firstWrite && DiscStatus != 0 && !(DiscStatus == 1 && NextSessionAddress.HasValue && _taoClosedSectors == 0))
        {
            return Sense(0x05, 0x21, 0x02); // not blank and not open for another session: no writable address
        }
        int expected = !firstWrite ? _taoNextLba : DiscStatus == 0 ? 0 : NextSessionAddress!.Value;
        if (lba != expected)
        {
            return Sense(0x05, 0x21, 0x02);
        }
        if (count == 0)
        {
            return Good(0);
        }
        int blockSize = (_modePage05[4] & 0x0F) is WriteParametersPage.DataBlockTypeMode1 or WriteParametersPage.DataBlockTypeMode2Form1 ? 2048 : 2352;
        if (data.Length != count * blockSize)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (lba + count > Capacity)
        {
            return Sense(0x05, 0x21, 0x00);
        }
        if (BufferFullEveryNWrites > 0 && ++_writesSinceBufferFull >= BufferFullEveryNWrites)
        {
            _writesSinceBufferFull = 0;
            WriteCommandCount--;
            return Sense(0x02, 0x04, 0x08);
        }
        if (WriteErrorAtLba is int bad && bad >= lba && bad < lba + count)
        {
            return Sense(0x03, 0x0C, 0x00);
        }

        if (firstWrite)
        {
            DataTrackWritten.SetLength(0);
            _taoStartLba = lba;
            // A drive that ignores the test-write bit (RecordsDuringTestWrite) records for real.
            _taoTestWrite = TestWriteActive && !RecordsDuringTestWrite;
        }
        if (CaptureWrites)
        {
            DataTrackWritten.Write(data);
        }
        _taoNextLba = lba + count;
        return Good((uint)data.Length);
    }

    /// <summary>READ TRACK INFORMATION (36 bytes): the invisible track of a blank disc, or track 1 once written.</summary>
    private ScsiExecutionResult ReadTrackInformation(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (RejectsReadTrackInformation)
        {
            return Sense(0x05, 0x20, 0x00);
        }
        int number = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
        int sessions = _dataSessions.Count;
        int audioTracks = _audioSessionTracks;
        if (number == 0xFF && WritesLikeDvd && RejectsInvisibleTrackShorthandOnDvd)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if ((cdb[1] & 0x03) != 0x01 || !(number is 1 or 0xFF || (number >= 1 && number <= audioTracks + sessions + 1)))
        {
            return Sense(0x05, 0x24, 0x00);
        }

        int capacity = Capacity;
        byte[] r = new byte[36];
        BinaryPrimitives.WriteUInt16BigEndian(r, 34);
        r[2] = 1; r[3] = 1; // track 1, session 1

        if (number >= 1 && number <= audioTracks)
        {
            // A track of the Session-at-Once first session: session 1, recorded, the track mode from its control bits
            // (bit 2 set for data), start at INDEX 01 and size up to the next track or the session's lead-out.
            var t = _recordedTracks[number - 1];
            int end = number < audioTracks ? _recordedTracks[number].Index01Lba : _audioSessionLeadOutLba;
            bool dataTrack = (t.CueControl & 0x40) != 0;
            r[2] = (byte)number;
            r[5] = (byte)(t.CueControl >> 4);
            r[6] = (byte)(!dataTrack ? 0x0F : _recordedDataMode == SaoDataMode.Mode2Xa ? 0x02 : 0x01); // data mode: 1 for Mode 1, 2 for Mode 2 XA, Fh for audio
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(8), t.Index01Lba);
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(24), end - t.Index01Lba);
            return CopyOut(r, data);
        }
        if (sessions > 0 && number - audioTracks >= 1 && number - audioTracks <= sessions)
        {
            // A recorded track (one per session): start in bytes 8-11, size in 24-27, not blank, no next writable address.
            var s = _dataSessions[number - audioTracks - 1];
            r[2] = (byte)number; r[3] = (byte)(SessionsBeforeData + number - audioTracks);
            r[5] = 0x04;
            r[6] = s.DataMode; // data mode: 1 Mode 1, 2 Mode 2 (MMC-5 6.27.3.4)
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(8), s.TrackStartLba);
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(24), s.TrackSectors);
            return CopyOut(r, data);
        }
        if (audioTracks + sessions > 0 && DiscStatus == 1 && NextSessionAddress is int next && (number == 0xFF || number == audioTracks + sessions + 1))
        {
            // The invisible track of an open disc: blank, starting at the next session's address, in a session of its own.
            int track = audioTracks + sessions + 1;
            r[2] = (byte)track; r[3] = (byte)(SessionsBeforeData + sessions + 1);
            r[6] = 0x40 | 0x01;
            int written = _taoNextLba > 0 ? _taoNextLba : next;
            if (_taoClosedSectors > 0)
            {
                // Flushed, not yet closed: an incomplete track with nothing more to write.
                r[5] = 0x04;
                r[6] = 0x01;
                BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(8), next);
                BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(24), _taoClosedSectors);
                return CopyOut(r, data);
            }
            int nwa = NextWritableAddressOverride ?? written;
            r[7] = 0x01;
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(8), next);
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(12), nwa);
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(16), Math.Max(0, capacity - nwa));
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(24), Math.Max(0, capacity - next));
            return CopyOut(r, data);
        }
        if (number != 1 && number != 0xFF)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (Recorded || _taoClosedSectors > 0 || DiscStatus != 0)
        {
            int size = Recorded ? RecordedLeadOutLba : _taoClosedSectors + (WritesLikeDvd ? 0 : 2);
            r[5] = 0x04; // data track
            r[6] = 0x01; // data mode 1, not blank, no next writable address
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(24), size);
        }
        else
        {
            int nwa = NextWritableAddressOverride ?? _taoNextLba;
            r[6] = 0x40 | 0x01; // blank
            r[7] = 0x01;        // next writable address valid
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(12), nwa);
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(16), Math.Max(0, capacity - nwa));
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(24), capacity);
        }
        return CopyOut(r, data);
    }

    /// <summary>
    /// CLOSE TRACK/SESSION. Closing the session of a flushed Track-at-Once track records the disc: READ (10) then reads
    /// the data back and READ TOC lists one data track. Multi-session 11b in the write parameters leaves it appendable.
    /// </summary>
    private ScsiExecutionResult CloseTrackSession(ReadOnlySpan<byte> cdb)
    {
        byte function = (byte)(cdb[2] & 0x07);
        LastCloseFunction = function;
        if (RejectsCloseSession)
        {
            return Sense(0x03, 0x0C, 0x00);
        }
        if (WritesLikeDvd)
        {
            return CloseDvd(cdb, function);
        }
        if (function != NativeWriteCommands.CloseFunctionSession || _taoClosedSectors == 0)
        {
            return Sense(0x05, 0x2C, 0x00); // command sequence error: nothing to close
        }

        RecordDataDisc(_taoClosedSectors, runOutSectors: 2, discStatus: (_modePage05[3] >> 6) == 3 ? 1 : 2);
        if ((cdb[1] & 0x01) != 0)
        {
            NotReadyResponses += CloseSessionBusyPolls;
        }
        return Good(0);
    }

    /// <summary>
    /// The data track written from <see cref="_taoStartLba"/> is now a closed session: READ (10) reads it and READ TOC
    /// lists it after the earlier ones. Left open (status 1), the next session's address is worked out the way the
    /// drive lays the disc out (<see cref="CdFirstSessionGapSectors"/>, <see cref="DvdFirstSessionGapSectors"/>).
    /// </summary>
    private void RecordDataDisc(int sectors, int runOutSectors, int discStatus)
    {
        int start = _taoStartLba;
        byte[] image = DataTrackWritten.ToArray();
        if (image.Length < sectors * 2048L)
        {
            Array.Resize(ref image, checked((int)(sectors * 2048L)));
        }
        if (start == 0)
        {
            _dataSessions.Clear();
            _laterSessionData.Clear();
            _recordedTracks = new();
            _audioSessionTracks = 0;
            _recordedCdText = false;
        }
        StoreSessionData(start, image);
        int end = start + sectors + runOutSectors; // CD Track-at-Once ends with two run-out blocks; DVD with none
        int sessionNumber = SessionsBeforeData + _dataSessions.Count + 1;
        int trackNumber = _audioSessionTracks + _dataSessions.Count + 1;
        // A DVD-R session left open with less on it than the drive's minimum still reports its lead-out there.
        // A DVD+R has no such minimum (measured 2026-11-13).
        int leadOut = discStatus == 1 && sessionNumber == 1 && IsDvd && !IsDvdPlusR ? Math.Max(end, DvdFirstSessionMinimumEndLba) : end;
        bool form1 = (_modePage05[4] & 0x0F) == WriteParametersPage.DataBlockTypeMode2Form1;
        _dataSessions.Add(new DataSession(start, sectors, leadOut, form1 ? (byte)2 : (byte)1, _modePage05[8],
            form1 ? _modePage05.AsSpan(WriteParametersPage.SubHeaderOffset, 4).ToArray() : null));
        Recorded = true;
        _recordedTracks.Add(((byte)trackNumber, start, 0x40)); // the CD-Text of an audio first session stays readable
        RecordedLeadOutLba = leadOut;
        DiscStatus = discStatus;
        NextSessionAddress = discStatus == 1 ? NextSessionStart(sessionNumber, leadOut) : null;
        _taoClosedSectors = 0;
        SessionClosed = true;
    }

    /// <summary>
    /// WRITE (10) on a DVD: DVD-R/-RW need write parameters first (and a reservation for Disc-At-Once, which the write
    /// may not pass); DVD+R takes data without either. Every WRITE carries whole 16-block (32 KiB) packets.
    /// </summary>
    private ScsiExecutionResult WriteDvd(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> data)
    {
        if (!IsPlusRLike && !_dvdModeSet)
        {
            return Sense(0x05, 0x2C, 0x00);
        }
        bool dao = !IsPlusRLike && (_modePage05[2] & 0x0F) == WriteParametersPage.WriteTypeSessionAtOnce;
        if (dao && ReservedSectors == 0)
        {
            return Sense(0x05, 0x2C, 0x00); // Disc-At-Once needs RESERVE TRACK first
        }
        int lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
        int count = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(7, 2));
        if (count % WriteParametersPage.DvdPacketBlocks != 0)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        // Blu-ray records whole 64 KiB clusters (32 sectors): a WRITE that starts or ends inside one is refused.
        if (IsBluRay && (count % NativeTaoDataWriter.BdClusterSectors != 0 || lba % NativeTaoDataWriter.BdClusterSectors != 0))
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (dao && lba + count > ReservedSectors)
        {
            return Sense(0x05, 0x21, 0x00);
        }
        if (!LayerJumpModeSet)
        {
            var written = WriteTrackAtOnce(cdb, data);
            if (IsBluRay && written.IsSuccess)
            {
                BdWrites.Add((lba, count));
            }
            return written;
        }

        // DVD-R DL layer jump: the address space is fixed (layer 0 is LBA 0 to C - 1, layer 1 C to 2C - 1 from the outer
        // edge in). Writing on layer 0 stops after the jump address (the end of layer 0 when none was set); the next
        // writable address is then the layer 1 LBA at the same radius, 2C - 1 - jump, and a WRITE anywhere else is
        // refused with 5/21/02 (invalid address for write).
        int capacity0 = Layer0Capacity;
        int jumpAddress = _layerJumpAddress ?? capacity0 - 1;
        if (_layer0Written == 0 && lba <= jumpAddress && lba + count - 1 > jumpAddress)
        {
            return Sense(0x05, 0x21, 0x02); // one WRITE may not run across the jump
        }
        int before = _taoNextLba;
        var result = WriteTrackAtOnce(cdb, data);
        if (!result.IsSuccess)
        {
            return result;
        }
        DvdWrites.Add((lba, count));
        if (_layer0Written == 0 && _taoNextLba == jumpAddress + 1 && before <= jumpAddress)
        {
            _layer0Written = jumpAddress + 1;
            _taoNextLba = 2 * capacity0 - 1 - jumpAddress;
        }
        return result;
    }

    /// <summary>Sectors in the open DVD track: across the jump on a DVD-R DL, the layer 0 part plus what followed on layer 1.</summary>
    private int OpenTrackSectors => _layer0Written > 0
        ? _layer0Written + (_taoNextLba - (2 * Layer0Capacity - _layer0Written))
        : _taoNextLba - _taoStartLba;

    /// <summary>
    /// CLOSE TRACK/SESSION on a DVD: close the flushed track (001b), then close the session (010b; appendable on DVD+R,
    /// and on DVD-R with multi-session 11b) or, on DVD+R only, finalize (101b).
    /// </summary>
    private ScsiExecutionResult CloseDvd(ReadOnlySpan<byte> cdb, byte function)
    {
        if (Profile is NativeTaoDataWriter.ProfileDvdRam or NativeTaoDataWriter.ProfileBdRe)
        {
            return Sense(0x05, 0x2C, 0x00); // nothing to close on DVD-RAM or BD-RE
        }
        if (Profile == NativeTaoDataWriter.ProfileDvdMinusRwRestricted)
        {
            // CLOSE SESSION brings a DVD-RW out of the intermediate state; harmless otherwise (libburn's cookbook).
            if (function != NativeWriteCommands.CloseFunctionSession)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            if (OverwriteState == RestrictedOverwriteState.Intermediate)
            {
                OverwriteState = RestrictedOverwriteState.Formatted;
            }
            SessionClosed = true;
            return Good(0);
        }
        if (IsDvdPlusRw)
        {
            // CLOSE SESSION on a DVD+RW stops a background format (libburn's cookbook); nothing else is accepted.
            if (function != NativeWriteCommands.CloseFunctionSession)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            if (BackgroundFormatStatus == 2)
            {
                BackgroundFormatStatus = 1;
            }
            SessionClosed = true;
            return Good(0);
        }

        if (function == NativeWriteCommands.CloseFunctionTrack)
        {
            int track = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(4, 2));
            if (_taoClosedSectors == 0)
            {
                return Sense(0x05, 0x2C, 0x00);
            }
            if (track != _dataSessions.Count + 1)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            _dvdTrackClosed = true;
            return Good(0);
        }

        bool finalize = function == (IsBdR ? NativeWriteCommands.CloseFunctionFinalizeBdR : NativeWriteCommands.CloseFunctionFinalizeDvdPlusR);
        if (function != NativeWriteCommands.CloseFunctionSession && !finalize)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (!_dvdTrackClosed)
        {
            return Sense(0x05, 0x2C, 0x00); // the track has to be closed first
        }
        if (finalize && (!IsPlusRLike || RejectsFinalize))
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (!finalize && CloseSessionBusyResponses > 0)
        {
            CloseSessionBusyResponses--;
            return Sense(0x02, 0x04, 0x07);
        }

        int status = finalize ? 2 : IsPlusRLike ? 1 : (_modePage05[3] >> 6) == 3 ? 1 : 2;
        RecordDataDisc(_taoClosedSectors, runOutSectors: 0, discStatus: status);
        _dvdTrackClosed = false;
        if (_closedLayer0Sectors > 0)
        {
            // A DVD-R DL closed after a layer jump: the drive records the shorter layer 0, after which the disc reads in
            // one run from LBA 0 and format 20h reports layer 0 as ending at the jump (a Plextor PX-760A did so, 2006).
            Layer0CapacitySectors = _closedLayer0Sectors;
            LayerBreakFixed = true;
            _closedLayer0Sectors = 0;
        }
        if ((cdb[1] & 0x01) != 0)
        {
            NotReadyResponses += CloseSessionBusyPolls;
        }
        return Good(0);
    }

    /// <summary>
    /// WRITE (10) on a DVD+RW: anywhere on the formatted disc, 2 KiB aligned; refused (5/30/10, medium not formatted)
    /// on a disc that was never formatted. What is written replaces what was there and reads back at once.
    /// </summary>
    private ScsiExecutionResult WriteOverwrite(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> data)
    {
        if (_ramFormatPollsLeft > 0)
        {
            return RamFormatInProgress(countPoll: false);
        }
        if ((IsDvdPlusRw && BackgroundFormatStatus is 0 or 1) || (Profile == NativeTaoDataWriter.ProfileDvdRam && !RamFormatted) ||
            (Profile == NativeTaoDataWriter.ProfileBdRe && !BdReFormatted))
        {
            return Sense(0x05, 0x30, 0x10);
        }
        int lba;
        int count;
        bool isWrite12 = cdb[0] == MmcCommandBuilder.OpCodeWrite12;
        bool streaming = false;
        if (isWrite12)
        {
            if (cdb.Length < 12)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
            count = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(6, 4));
            if (count < 0)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            streaming = (cdb[10] & MmcCommandBuilder.Write12StreamingBit) != 0;
            Write12CommandCount++;
            if (streaming)
            {
                StreamingWrite12CommandCount++;
            }
            Write12Log.Add((lba, count, streaming));
        }
        else
        {
            lba = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(2, 4));
            count = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(7, 2));
        }
        if (streaming && RejectsPartialBlockStreamingWrite)
        {
            // Streaming skips the drive's read-modify-write, so a partial error-correction block is refused (the LG
            // BP50NB40 answered a 27-sector streaming WRITE (12) on BD-RE with 5/24/00, 2026-11-26).
            int block = IsBluRay ? NativeTaoDataWriter.BdClusterSectors : NativeTaoDataWriter.DvdRamEccBlockSectors;
            if (lba % block != 0 || count % block != 0)
            {
                return Sense(0x05, 0x24, 0x00);
            }
        }
        if (Profile == NativeTaoDataWriter.ProfileDvdMinusRwRestricted)
        {
            // 32 KiB alignment; a partly formatted disc takes nothing past its formatted part; the intermediate
            // state is written in sequence, without gaps.
            if (lba % WriteParametersPage.DvdPacketBlocks != 0 || count % WriteParametersPage.DvdPacketBlocks != 0)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            if (OverwriteState == RestrictedOverwriteState.PartlyFormatted && lba + count > PartlyFormattedSectors)
            {
                return Sense(0x05, 0x21, 0x00);
            }
            if (OverwriteState == RestrictedOverwriteState.Intermediate && lba * 2048L > (DataDiscImage?.Length ?? 0))
            {
                return Sense(0x05, 0x21, 0x02);
            }
        }
        if (count == 0)
        {
            return Good(0);
        }
        if (data.Length != count * 2048)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (lba < 0 || lba + count > Capacity)
        {
            return Sense(0x05, 0x21, 0x00);
        }
        if (BufferFullEveryNWrites > 0 && ++_writesSinceBufferFull >= BufferFullEveryNWrites)
        {
            _writesSinceBufferFull = 0;
            WriteCommandCount--;
            return Sense(0x02, 0x04, 0x08);
        }
        if (WriteErrorAtLba is int bad && bad >= lba && bad < lba + count)
        {
            return Sense(0x03, 0x0C, 0x00);
        }

        if (CaptureWrites)
        {
            // 64-bit byte offsets: a BD-RE or BDXL address times 2,048 passes 2 GiB at sector 1,048,576. The simulator keeps
            // the written part of the disc in one array, so a write that would need more than an array can hold fails
            // as a medium error instead of wrapping to a negative offset.
            byte[] image = DataDiscImage ?? Array.Empty<byte>();
            long end = (lba + (long)count) * 2048;
            if (end > Array.MaxLength)
            {
                return Sense(0x03, 0x0C, 0x00);
            }
            if (image.Length < end)
            {
                Array.Resize(ref image, (int)end);
            }
            data.CopyTo(image.AsSpan((int)(lba * 2048L)));
            DataDiscImage = image;
        }
        Recorded = true;
        _recordedTracks = new() { (1, 0, 0x40) };
        _audioSessionTracks = 0;
        _recordedCdText = false;
        RecordedLeadOutLba = Math.Max(RecordedLeadOutLba, lba + count);
        return Good((uint)data.Length);
    }

    /// <summary>
    /// FORMAT UNIT on a DVD+RW: format type 26h with the libburn layout (CDB byte 1 0x11, list byte 3 = 8, type in
    /// byte 8 bits 7–2). Starts a background format; with Immed the drive is briefly not ready.
    /// </summary>
    private ScsiExecutionResult FormatUnit(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> list)
    {
        if (RejectsFormatUnit)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (Profile == NativeTaoDataWriter.ProfileBdRe)
        {
            // Format 00h (the default) with one of AcceptedBdReDefaultTypeParameters (libburn's block length 2,048 unless
            // set); 30h (spare areas, type parameter = spare area size) and 31h (no spare areas, type parameter = block
            // length) as MMC-6 Table 242 lists them. Blocks, as offered by READ FORMAT CAPACITIES, never exceed the disc.
            uint bdBlocks = BinaryPrimitives.ReadUInt32BigEndian(list.Slice(4, 4));
            byte bdType = list.Length >= 12 ? (byte)(list[8] >> 2) : (byte)0xFF;
            int bdTypeParameter = list.Length >= 12 ? (list[9] << 16) | (list[10] << 8) | list[11] : -1;
            bool typeOk = bdType switch
            {
                NativeWriteCommands.FormatTypeDefault => AcceptedBdReDefaultTypeParameters.Contains(bdTypeParameter),
                NativeWriteCommands.FormatTypeBdReNoSpareAreas => bdTypeParameter == 0x000800,
                NativeWriteCommands.FormatTypeBdReSpareAreas => true,
                _ => false
            };
            if (cdb[1] != 0x11 || list.Length < 12 || list[3] != 8 || !typeOk || bdBlocks == 0 || bdBlocks > (uint)Capacity)
            {
                return Sense(0x05, 0x26, 0x00);
            }
            FormatUnitCount++;
            LastFormatParameters = list[..12].ToArray();
            LastBdFormatType = bdType;
            BdReFormatted = true;
            if (bdType != NativeWriteCommands.FormatTypeDefault)
            {
                CapacitySectors = (int)bdBlocks; // the user blocks this format leaves
            }
            if ((list[1] & 0x02) != 0)
            {
                NotReadyResponses += 1;
            }
            return Good(0);
        }
        if (Profile == NativeTaoDataWriter.ProfileBdR)
        {
            // MMC-6 6.4: a blank BD-R takes type 00h (the drive's default; blocks and type parameter ignored) or 32h (full
            // format with spare areas; blocks = the minimum to format), sub-type 01b (SRM without POW) or 00b (SRM+POW).
            byte bdType = list.Length >= 12 ? (byte)(list[8] >> 2) : (byte)0xFF;
            int subType = list.Length >= 12 ? list[8] & 0x03 : 0;
            uint bdBlocks = BinaryPrimitives.ReadUInt32BigEndian(list.Slice(4, 4));
            bool typeOk = bdType == NativeWriteCommands.FormatTypeDefault ||
                          (bdType == NativeWriteCommands.FormatTypeBdRSpareAreas && bdBlocks > 0 && bdBlocks <= (uint)Capacity);
            if (cdb[1] != 0x11 || list.Length < 12 || list[3] != 8 || !typeOk || subType > 1)
            {
                return Sense(0x05, 0x26, 0x00);
            }
            if (BdRFormatted || DiscStatus != 0 || _taoNextLba != 0)
            {
                return Sense(0x05, 0x2C, 0x00); // only a blank, unformatted disc can be formatted
            }
            FormatUnitCount++;
            LastFormatParameters = list[..12].ToArray();
            LastBdFormatType = bdType;
            BdRFormatted = true;
            if (bdType == NativeWriteCommands.FormatTypeBdRSpareAreas)
            {
                CapacitySectors = (int)bdBlocks; // spare areas are taken out of the user data zone
            }
            if ((list[1] & 0x02) != 0)
            {
                NotReadyResponses += 1;
            }
            return Good(0);
        }
        if (Profile == NativeTaoDataWriter.ProfileDvdRam)
        {
            return FormatDvdRam(cdb, list);
        }
        if (Profile == NativeTaoDataWriter.ProfileDvdMinusRwRestricted)
        {
            // Format 13h with 0 blocks and packet size 16 expands a partly formatted DVD-RW to the intermediate state.
            if (cdb[1] != 0x11 || list.Length < 12 || list[3] != 8 || (list[8] >> 2) != NativeWriteCommands.FormatTypeDvdMinusRwExpand ||
                list[11] != 16 || OverwriteState != RestrictedOverwriteState.PartlyFormatted)
            {
                return Sense(0x05, 0x26, 0x00);
            }
            FormatUnitCount++;
            LastFormatParameters = list[..12].ToArray();
            OverwriteState = RestrictedOverwriteState.Intermediate;
            return Good(0);
        }
        if (!IsDvdPlusRw)
        {
            return Sense(0x05, 0x20, 0x00); // only DVD+RW and DVD-RW formatting are simulated
        }
        if (cdb[1] != 0x11 || list.Length < 12 || list[3] != 8 || (list[8] >> 2) != NativeWriteCommands.FormatTypeDvdPlusRw)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        uint blocks = BinaryPrimitives.ReadUInt32BigEndian(list.Slice(4, 4));
        if (blocks != 0xFFFFFFFF && blocks > (uint)Capacity)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        bool restart = (list[11] & 0x01) != 0;
        if ((BackgroundFormatStatus == 1 && !restart) || (BackgroundFormatStatus == 0 && restart))
        {
            return Sense(0x05, 0x26, 0x00);
        }
        FormatUnitCount++;
        LastFormatParameters = list[..12].ToArray();
        BackgroundFormatStatus = 2;
        if ((list[1] & 0x02) != 0)
        {
            NotReadyResponses += 1;
        }
        return Good(0);
    }

    /// <summary>
    /// FORMAT UNIT on a DVD-RAM (MMC-5 6.5): FmtData with format code 001b, a list header with descriptor length 8,
    /// then format type 00h (full format) whose type-dependent parameter is the block length, which must be 2,048,
    /// and a number of blocks from 1 up to what READ FORMAT CAPACITIES offers. Anything else is refused with 5/26/00
    /// before the disc changes. With Immed the drive answers 2/04/04 for <see cref="RamFormatBusyPolls"/> polls.
    /// </summary>
    private ScsiExecutionResult FormatDvdRam(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> list)
    {
        if (cdb[1] != 0x11 || list.Length < 12 || list[3] != 8)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        uint blocks = BinaryPrimitives.ReadUInt32BigEndian(list.Slice(4, 4));
        int blockLength = (list[9] << 16) | (list[10] << 8) | list[11];
        if ((list[8] >> 2) != NativeWriteCommands.FormatTypeDefault || (list[8] & 0x03) != 0 || blockLength != 2048 ||
            blocks == 0 || blocks > (uint)Capacity)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        FormatUnitCount++;
        LastFormatParameters = list[..12].ToArray();
        DataDiscImage = null; // a full format leaves nothing readable of what was there
        Recorded = false;
        FormatProgressSent.Clear();
        if ((list[1] & 0x02) != 0 && RamFormatBusyPolls > 0)
        {
            _ramFormatPollsLeft = RamFormatBusyPolls;
            RamFormatted = false;
        }
        else
        {
            RamFormatted = true;
        }
        return Good(0);
    }

    /// <summary>
    /// 2/04/04 (not ready, format in progress) with the sense-key specific progress indication (SPC-4 4.5.2.4.4):
    /// SKSV in byte 15 bit 7, the fraction done of 65,536 in bytes 16–17. A counted poll moves the format on.
    /// </summary>
    private ScsiExecutionResult RamFormatInProgress(bool countPoll)
    {
        int done = (RamFormatBusyPolls - _ramFormatPollsLeft) * 65536 / RamFormatBusyPolls;
        if (countPoll && --_ramFormatPollsLeft == 0)
        {
            RamFormatted = true;
        }
        FormatProgressSent.Add(done);
        byte[] sense = new byte[18];
        sense[0] = 0x70;
        sense[2] = 0x02;
        sense[7] = 10;
        sense[12] = 0x04;
        sense[13] = 0x04;
        sense[15] = 0x80;
        sense[16] = (byte)(done >> 8);
        sense[17] = (byte)done;
        return ScsiExecutionResult.CheckCondition(0x02, 0, sense);
    }

    /// <summary>READ DISC STRUCTURE: only format 20h (DVD+R DL layer boundary) is simulated, the growisofs layout.</summary>
    private ScsiExecutionResult ReadDiscStructure(ReadOnlySpan<byte> cdb, Span<byte> data)
    {
        if (IsBluRay && (cdb[1] & 0x0F) == 1 && cdb[7] == 0x00)
        {
            // MMC-6 Table 441: 4-byte header (data length 4,098), then the DI units of the PIC zone, 112 bytes each. Laid
            // out as a real drive returned them (LG BP50NB40, 2026-11-26): "DI", the DI format, byte 3 = the number of
            // units in the block in bits 7-3, byte 5 = the unit's sequence number, the disc type at 8-10 ("BDR" /
            // "BDW"), byte 12 = layer count in the high nibble and 2 (BD-R) or 4 (BD-RE) in the low nibble, the media
            // ID (manufacturer at 100-105, media type at 106-108) and a product revision at 111.
            if (RejectsBdDiscInformation)
            {
                return Sense(0x05, 0x24, 0x00);
            }
            byte[] di = new byte[BdDiscInformation.FullReplyLength];
            BinaryPrimitives.WriteUInt16BigEndian(di, BdDiscInformation.FullReplyLength - 2);
            int layers = Math.Clamp(BdLayerCount, 1, BdDiscInformation.MaxLayers);
            int units = layers;
            bool rewritable = Profile == NativeTaoDataWriter.ProfileBdRe;
            for (int i = 0; i < units; i++)
            {
                var unit = di.AsSpan(BdDiscInformation.HeaderLength + i * BdDiscInformation.UnitLength, BdDiscInformation.UnitLength);
                unit[0] = (byte)'D';
                unit[1] = (byte)'I';
                unit[2] = 0x01;
                unit[3] = (byte)(units << 3);
                unit[5] = (byte)i;
                System.Text.Encoding.ASCII.GetBytes(rewritable ? "BDW" : "BDR").CopyTo(unit[8..]);
                unit[BdDiscInformation.LayerStructureByte] = (byte)((layers << 4) | (rewritable ? 0x04 : 0x02));
                System.Text.Encoding.ASCII.GetBytes("SIMDSC").CopyTo(unit[100..]);
                System.Text.Encoding.ASCII.GetBytes("000").CopyTo(unit[106..]);
            }
            return CopyOut(di, data);
        }
        if (cdb[7] == NativeWriteCommands.FormatManualLayerJump && IsDvdMinusRDualLayer && OffersLayerJump)
        {
            // Format 23h: header, 4 reserved bytes, the jump address (ntddcdvd.h DVD_DUAL_LAYER_MANUAL_LAYER_JUMP). With
            // none set the field is all ones here; drives differ (ImgBurn shows "Not Specified" for some).
            byte[] jump = new byte[NativeWriteCommands.ManualLayerJumpLength];
            BinaryPrimitives.WriteUInt16BigEndian(jump, NativeWriteCommands.ManualLayerJumpLength - 2);
            BinaryPrimitives.WriteUInt32BigEndian(jump.AsSpan(8), _layerJumpAddress is int set ? (uint)set : uint.MaxValue);
            return CopyOut(jump, data);
        }
        if (IsDvd && (cdb[1] & 0x0F) == 0 && cdb[7] == BookTypeService.FormatCodePhysicalFormatInformation)
        {
            byte[] pfi = new byte[20];
            BinaryPrimitives.WriteUInt16BigEndian(pfi, 18);
            pfi[4] = (byte)(((byte)DvdBookType << 4) | (DvdPartVersion & 0x0F));
            return CopyOut(pfi, data);
        }
        if (cdb[7] != NativeWriteCommands.FormatLayerBoundary || !(IsDvdPlusRDualLayer || IsDvdMinusRDualLayer))
        {
            return Sense(0x05, 0x24, 0x00);
        }
        byte[] r = new byte[NativeWriteCommands.LayerBoundaryLength];
        BinaryPrimitives.WriteUInt16BigEndian(r, NativeWriteCommands.LayerBoundaryLength - 2);
        r[4] = (byte)(LayerBreakFixed ? 0x80 : 0x00);
        BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(8), Layer0Capacity);
        return CopyOut(r, data);
    }

    /// <summary>
    /// SEND DISC STRUCTURE format 20h on a blank DVD+R DL: sets layer 0's capacity (a multiple of 16, no larger than
    /// it was). Refused once fixed or after writing has begun.
    /// </summary>
    private ScsiExecutionResult SendDiscStructure(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> list)
    {
        int length = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(8, 2));
        if (cdb[7] == NativeWriteCommands.FormatManualLayerJump)
        {
            return SendManualLayerJump(length, list);
        }
        if (cdb[7] == BookTypeService.FormatCodePhysicalFormatInformation)
        {
            if (RejectsMmcBookType || (!IsDvdPlusR && Profile != NativeTaoDataWriter.ProfileDvdPlusRw) ||
                length < 5 || list.Length < 5)
            {
                return Sense(0x05, 0x24, 0x00);
            }

            byte nibble = (byte)((list[4] >> 4) & 0x0F);
            if (!Enum.IsDefined(typeof(DvdBookType), nibble))
            {
                return Sense(0x05, 0x26, 0x00);
            }

            DvdBookType = (DvdBookType)nibble;
            return Good(0);
        }
        // Format 20h is for DVD+R DL only; the Pioneer R11 reference: "The Format Code 20h does not work for DVD-R DL disc."
        if (cdb[7] != NativeWriteCommands.FormatLayerBoundary || !IsDvdPlusRDualLayer || length != NativeWriteCommands.LayerBoundaryLength ||
            list.Length < length || list[1] != NativeWriteCommands.LayerBoundaryLength - 2)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (LayerBreakFixed || DiscStatus != 0 || _taoNextLba != 0)
        {
            return Sense(0x05, 0x2C, 0x00);
        }
        int layer0 = BinaryPrimitives.ReadInt32BigEndian(list.Slice(8, 4));
        if (layer0 <= 0 || layer0 % WriteParametersPage.DvdPacketBlocks != 0 || layer0 > Layer0Capacity)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        if (RejectsLayerBreak && !SetsLayerBreakDespiteError)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        LayerBreakSent = layer0;
        Layer0CapacitySectors = layer0;
        LayerBreakFixed = true;
        return RejectsLayerBreak ? Sense(0x05, 0x26, 0x00) : Good(0);
    }

    /// <summary>
    /// SEND DISC STRUCTURE 23h on a blank DVD-R DL set to layer jump: the last layer 0 address before the jump, which
    /// has to end a 16-sector ECC block inside layer 0. Formats 21h–24h need Layer Jump Recording and never apply to
    /// DVD+R DL (Pioneer R11 reference, table 35 and its notes).
    /// </summary>
    private ScsiExecutionResult SendManualLayerJump(int length, ReadOnlySpan<byte> list)
    {
        if (!IsDvdMinusRDualLayer || !OffersLayerJump || length != NativeWriteCommands.ManualLayerJumpLength ||
            list.Length < length || list[1] != NativeWriteCommands.ManualLayerJumpLength - 2)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        if (!LayerJumpModeSet || DiscStatus != 0 || _taoNextLba != 0)
        {
            return Sense(0x05, 0x2C, 0x00); // command sequence error: not in layer jump mode, or writing has begun
        }
        int address = BinaryPrimitives.ReadInt32BigEndian(list.Slice(8, 4));
        if (address < WriteParametersPage.DvdPacketBlocks - 1 || (address + 1) % WriteParametersPage.DvdPacketBlocks != 0 ||
            address >= Layer0Capacity || RejectsLayerJump)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        _layerJumpAddress = address;
        LayerJumpAddressSent = address;
        return Good(0);
    }

    /// <summary>RESERVE TRACK (ARSV 0, RMZ 0) on a blank DVD-R/-RW set to Disc-At-Once: the size in CDB bytes 5–8.</summary>
    private ScsiExecutionResult ReserveTrack(ReadOnlySpan<byte> cdb)
    {
        if (RejectsReserveTrack)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        bool dao = IsDvd && _dvdModeSet && (_modePage05[2] & 0x0F) == WriteParametersPage.WriteTypeSessionAtOnce;
        if (!dao || DiscStatus != 0 || ReservedSectors != 0 || _taoNextLba != 0)
        {
            return Sense(0x05, 0x2C, 0x00);
        }
        int size = BinaryPrimitives.ReadInt32BigEndian(cdb.Slice(5, 4));
        if ((cdb[1] & 0x03) != 0 || size <= 0 || size > Capacity)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        ReservedSectors = size;
        return Good(0);
    }

    /// <summary>SET STREAMING type 0: one 28-byte performance descriptor; the write speed is write size (kB) over time (ms).</summary>
    private ScsiExecutionResult SetStreaming(ReadOnlySpan<byte> cdb, ReadOnlySpan<byte> data)
    {
        if (RejectsSetStreaming)
        {
            return Sense(0x05, 0x20, 0x00);
        }
        int length = BinaryPrimitives.ReadUInt16BigEndian(cdb.Slice(9, 2));
        if (cdb[8] != 0 || length != NativeWriteCommands.PerformanceDescriptorLength || data.Length < length)
        {
            return Sense(0x05, 0x24, 0x00);
        }
        int writeSize = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        int writeTime = BinaryPrimitives.ReadInt32BigEndian(data.Slice(24, 4));
        if (writeSize <= 0 || writeTime <= 0)
        {
            return Sense(0x05, 0x26, 0x00);
        }
        LastPerformanceDescriptor = data[..length].ToArray();
        WriteSpeedSet = (int)((long)writeSize * 1000 / writeTime);
        return Good(0);
    }

    private static byte[] CreateDefaultModePage01()
    {
        byte[] p = new byte[ModePage01Parameters.StandardPageLength];
        p[0] = ModePage01Parameters.PageCode;
        p[1] = ModePage01Parameters.StandardPageLength - 2; // 0x0A
        p[2] = 0x00;
        p[3] = 0x05; // default Read Retry Count = 5
        p[8] = 0x05; // default Write Retry Count = 5
        return p;
    }

    private static byte[] CreateDefaultModePage05()
    {
        byte[] p = new byte[0x34];
        p[0] = WriteParametersPage.PageCode;
        p[1] = 0x32;
        p[2] = 0x01; // write type TAO, as drives usually come up
        p[3] = 0x04; // track mode: data
        p[4] = 0x08; // data block type: Mode 1
        p[14] = 0x00; p[15] = 0x96; // audio pause length 150
        return p;
    }

    private static ScsiExecutionResult CopyOut(ReadOnlySpan<byte> response, Span<byte> data)
    {
        int n = Math.Min(response.Length, data.Length);
        response.Slice(0, n).CopyTo(data);
        return Good((uint)n);
    }

    private static ScsiExecutionResult Good(uint transferred) => ScsiExecutionResult.Success(transferred);

    private static byte[] CreateSenseBytes(byte key, byte asc, byte ascq)
    {
        byte[] sense = new byte[18];
        sense[0] = 0x70;
        sense[2] = key;
        sense[7] = 10;
        sense[12] = asc;
        sense[13] = ascq;
        return sense;
    }

    private static ScsiExecutionResult Sense(byte key, byte asc, byte ascq) =>
        ScsiExecutionResult.CheckCondition(0x02, 0, CreateSenseBytes(key, asc, ascq));

    /// <summary>A cue sheet checked the way a drive checks it.</summary>
    private sealed class CueSheetState
    {
        public required byte[] Raw { get; init; }
        public bool CdText { get; init; }
        public int LeadOutLba { get; init; }
        public int FirstWriteLba { get; init; }
        public List<(byte TrackNumber, int Index01Lba, byte CueControl)> Tracks { get; init; } = new();
        public SaoDataMode DataMode { get; init; }
        public int DataBlockSize => DataMode == SaoDataMode.Mode2Xa ? NativeSaoAudioWriter.Mode2XaSectorSize : NativeSaoAudioWriter.DataSectorSize;

        /// <summary>First LBA after a mixed-mode CD's data track (2,048 or 2,336 bytes/sector); -150 when there is none.</summary>
        public int DataEndLba { get; init; } = SaoAudioLayout.FirstWritableLba;

        public static CueSheetState? Parse(ReadOnlySpan<byte> sheet, VirtualMmcDrive drive)
        {
            int entries = sheet.Length / 8;
            int i = 0;
            byte sessionFormat = drive._modePage05[8];

            // Optional media catalog number: two ADR 2 entries of ASCII digits.
            if ((sheet[0] & 0x0F) == 0x02)
            {
                if (entries < 2 || (sheet[8] & 0x0F) != 0x02) return null;
                for (int k = 1; k < 8; k++) if (!char.IsAsciiDigit((char)sheet[k])) return null;
                for (int k = 9; k < 15; k++) if (!char.IsAsciiDigit((char)sheet[k])) return null;
                i = 2;
            }

            // Lead-in.
            if (i >= entries) return null;
            var leadIn = sheet.Slice(i * 8, 8);
            if ((leadIn[0] & 0x0F) != 0x01 || leadIn[1] != 0 || leadIn[2] != 0) return null;
            bool cdText;
            if (leadIn[3] == SaoCueSheetBuilder.DataFormLeadInWithRw)
            {
                if (!drive.OffersRwSubchannel) return null;
                var t = new Msf(leadIn[5], leadIn[6], leadIn[7]);
                bool zero = t == default;
                if (!zero && (t != drive.LeadInStart || drive.RejectsLeadInTimeInCueSheet)) return null;
                cdText = true;
            }
            else if (sessionFormat == WriteParametersPage.SessionFormatCdRomXa && leadIn[3] == SaoCueSheetBuilder.DataFormMode2XaLeadIn)
            {
                if (drive.RejectsXaLeadInDataForm) return null;
                cdText = false;
            }
            else if (leadIn[3] == SaoCueSheetBuilder.DataFormGenerated)
            {
                cdText = false;
            }
            else
            {
                return null;
            }
            i++;

            // Tracks: ISRC pairs, INDEX 00 / 01 entries, times strictly increasing.
            byte expectedDataForm = sessionFormat == WriteParametersPage.SessionFormatCdRomXa
                ? SaoCueSheetBuilder.DataFormMode2Xa
                : SaoCueSheetBuilder.DataFormMode1;
            var tracks = new List<(byte TrackNumber, int Index01Lba, byte CueControl)>();
            int expectedTrack = 1;
            int lastLba = int.MinValue;
            bool sawIndex01ForTrack = false;
            bool firstEntry = true;
            bool sawAudio = false;
            int? dataEnd = null;
            for (; i < entries - 1; i++)
            {
                var e = sheet.Slice(i * 8, 8);
                int adr = e[0] & 0x0F;
                if (adr == 0x03)
                {
                    if (e[1] != expectedTrack + (sawIndex01ForTrack ? 1 : 0) && e[1] != expectedTrack) return null;
                    for (int k = 2; k < 8; k++) if (!char.IsAsciiLetterOrDigit((char)e[k])) return null;
                    continue;
                }
                bool dataEntry = (e[0] & 0x40) != 0;
                if (adr != 0x01 || e[3] != (dataEntry ? expectedDataForm : SaoCueSheetBuilder.DataFormAudio)) return null;
                if (dataEntry && sawAudio) return null; // a mixed-mode CD has its data first
                if (!dataEntry && !sawAudio)
                {
                    sawAudio = true;
                    dataEnd = new Msf(e[5], e[6], e[7]).ToLba();
                }

                int tno = e[1];
                if (sawIndex01ForTrack && tno == expectedTrack + 1)
                {
                    expectedTrack++;
                    sawIndex01ForTrack = false;
                }
                if (tno != expectedTrack) return null;

                int lba = new Msf(e[5], e[6], e[7]).ToLba();
                if (firstEntry && (e[2] != 0 || lba != SaoAudioLayout.FirstWritableLba)) return null; // track 1 INDEX 00 at 00:00:00
                if (lba <= lastLba) return null;
                if (e[2] == 0 && sawIndex01ForTrack) return null;
                if (e[2] == 1)
                {
                    sawIndex01ForTrack = true;
                    tracks.Add(((byte)tno, lba, (byte)(e[0] & 0xF0)));
                }
                else if (e[2] != 0) return null;
                lastLba = lba;
                firstEntry = false;
            }
            if (!sawIndex01ForTrack) return null;

            bool anyData = tracks.Any(tr => (tr.CueControl & 0x40) != 0);
            if (!anyData && sessionFormat == WriteParametersPage.SessionFormatCdRomXa) return null;

            byte expectedLeadOutForm = (tracks[^1].CueControl & 0x40) != 0 && sessionFormat == WriteParametersPage.SessionFormatCdRomXa
                ? SaoCueSheetBuilder.DataFormMode2XaLeadIn
                : SaoCueSheetBuilder.DataFormGenerated;
            var leadOut = sheet.Slice((entries - 1) * 8, 8);
            if ((leadOut[0] & 0x0F) != 0x01 || leadOut[1] != SaoCueSheetBuilder.LeadOutTrackNumber || leadOut[2] != 0x01 ||
                leadOut[3] != expectedLeadOutForm)
            {
                return null;
            }
            int leadOutLba = new Msf(leadOut[5], leadOut[6], leadOut[7]).ToLba();
            if (leadOutLba <= lastLba) return null;

            SaoDataMode dataMode = !anyData
                ? SaoDataMode.None
                : sessionFormat == WriteParametersPage.SessionFormatCdRomXa
                    ? SaoDataMode.Mode2Xa
                    : SaoDataMode.Mode1;
            return new CueSheetState
            {
                Raw = sheet.ToArray(),
                CdText = cdText,
                LeadOutLba = leadOutLba,
                Tracks = tracks,
                DataMode = dataMode,
                DataEndLba = anyData ? dataEnd ?? leadOutLba : SaoAudioLayout.FirstWritableLba,
                FirstWriteLba = cdText ? drive.LeadInStart.ToLba() : SaoAudioLayout.FirstWritableLba
            };
        }
    }
}
