# F19 · Which FILE records does Windows update in the MFT mirror?

Server 2025 mirrored meaningful changes to FILEs 0, 5 and 9 on the measured 64 KiB-cluster volume. It left the mirrors of newly allocated ordinary files and a security metadata extension above 23 stale. Even at disk-full refusal, FILEs 12–23 stayed unchanged. The native investigation is complete. DiscUtils now uses the reviewed geometry-limited 16-record policy for ordinary writes. The precise Windows boundary remains unresolved.

## What DiscUtils does at 385c59c7

| Path | Behavior and assumptions |
|---|---|
| Format | `NtfsFormatter.Format` chooses a cluster of `max(4096, bytesPerSector)`, 1024-byte FILE records and 4096-byte index buffers. It allocates eight initial clusters for the primary record stream and one fixed mirror cluster halfway across the volume. `CreateFixedSystemFile` zeroes that cluster. The fixed-run nonresident attribute constructor sets allocated, data and initialized lengths to the full extent. At the usual 4096-byte cluster size this provides exactly four record slots. Initialization of stream bytes and initialization of valid FILE records are distinct. [Formatter](../Library/DiscUtils.Ntfs/NtfsFormatter.cs) · [Attribute lengths](../Library/DiscUtils.Ntfs/NonResidentAttributeRecord.cs) |
| Bootstrap and growth | `InitializeNew` wipes the primary record and bitmap streams, marks record 0 present, then writes and flushes its bootstrap record directly. The formatter installs the lookup callback after initially creating records 0–3. Later metadata and security updates go through the ordinary writer. There is no final sweep that serializes every mirror slot. As the primary grows, empty FILE records are written through `WriteRecord` before newly allocated records are put in use. The primary growth batch is independent of the mirror length. [MFT](../Library/DiscUtils.Ntfs/MasterFileTable.cs) |
| Existing volume geometry | The BPB provides separate FILE and index size codes. For supported encodings, a positive code counts clusters and a negative code specifies a power of two in bytes. Four FILE records can occupy less than, exactly, or more than one cluster. File record size must be measured independently of the allocation unit. [BPB](../Library/DiscUtils.Ntfs/BiosParameterBlock.cs) |
| Allocation conventions | The formatter creates reserved records 12–15. The allocator searches those slots in reverse for MFT overflow, and starts normal allocation at 24. A metadata file can itself have a record number above 23. Neither allocation threshold tests whether a mirror slot should follow a write. [MFT allocation](../Library/DiscUtils.Ntfs/MasterFileTable.cs) |
| Ordinary updates | File-stream flush/close updates standard information and the directory entry. Dirty files resolve attribute overflow and write their records through the MFT. Allocation and deletion also write FILE records. `WriteRecord` clears one buffer, serializes once, writes and flushes the primary, and handles dirty MFT self-metadata. If the index is below 4 and lookup succeeds it writes the same serialized bytes at the corresponding offset of the mirror data stream. This gate does not consult the three mirror lengths or the cluster/record ratio. [Stream](../Library/DiscUtils.Ntfs/NtfsFileStream.cs) · [File persistence](../Library/DiscUtils.Ntfs/File.cs) · [Writer](../Library/DiscUtils.Ntfs/MasterFileTable.cs) |
| Journal recovery | When a staged cluster intersects the supported primary prefix, `AddMftMirror` constructs a prefix from staged and existing data. For cluster size C and record size R, its byte bound is `max(4R, min(C, 16R))`, further capped at whole records in the declared data length. It validates bounds/nonoverlap, the base FILE, its data run and contiguous destination against the BPB. The reader requires initialized length equal to data length, allocation covering that length, and a consistent run list. Replay preserves bytes beyond its bound and the fallback copy of an unchanged damaged primary. It flushes mirror clusters before primary metadata to preserve retryability. This is a recovery policy with different write ordering and failure semantics. [Replay](../Library/DiscUtils.Ntfs/NtfsJournal.cs) · [Validation](../Library/DiscUtils.Ntfs/Journal/LogFileStorage.cs) · [Durability](ntfs-journal-replay-durability.md) |
| Consistency checker | The checker bootstraps the primary MFT, verifies primary FILE records against the bitmap, checks cluster ranges, directories, indexes, object IDs and selected well-known files. There is no per-slot comparison of primary and mirror contents. A passing check cannot answer F19. [Checker](../Library/DiscUtils.Ntfs/NtfsFileSystemChecker.cs) |

Commit `35319d2e` (#72) fixed double serialization. Each serialization advanced the update-sequence word, so the two on-disk images could differ even when their logical FILE content agreed. Its test grows an MFT with 400 files and compares slots 0–3 byte-for-byte. The volume-label test checks slot 3. Commit `d602a08f` (#97) added replay, including tests for slots 0–3, mirror-write interruption/retry, and a synthetic change to slot 4 on the large-cluster Windows layout with the tail from slot 16 preserved. PR #107 recorded the higher-slot interoperability failure. These tests exercise three different contracts. [Ordinary writer test](../Tests/LibraryTests/Ntfs/NtfsFileSystemTest.cs) · [Label test](../Tests/LibraryTests/Ntfs/NtfsVolumeLabelTest.cs) · [Replay tests](../Tests/LibraryTests/Ntfs/Journal/NtfsJournalSafetyTest.cs)

## Independent evidence

Microsoft documents the first 16 MFT records as reserved for special files and identifies record 5 as the root. The ntfs-3g boot reader computes storage for the greater of four records or one cluster's worth of records. Its mount check reads fixup-restored records and compares the primary's used byte span up to `FILE_first_user` (16). The used span includes the stored update sequence array. This explains why serialization can matter and why a successful ntfs-3g probe does not establish a native writer cutoff. [Microsoft MFT notes](https://learn.microsoft.com/en-us/windows/win32/devnotes/master-file-table) · [ntfs-3g geometry](https://github.com/tuxera/ntfs-3g/blob/edge/libntfs-3g/bootsect.c) · [Mount check](https://github.com/tuxera/ntfs-3g/blob/edge/libntfs-3g/volume.c) · [Record constants](https://github.com/tuxera/ntfs-3g/blob/edge/include/ntfs-3g/layout.h)

Earlier controlled Linux writes on three 64 KiB-cluster volumes caused the ntfs-3g read-write probe to report record 5 and exit 13. Copying primary records 5 and 9 on separate control copies restored probe success and the expected file checks. The independent Test-Fixtures inventory covered twelve imported NTFS images. Eleven hold four slots. The 64 KiB kitchen image holds 64 initialized 1024-byte slots, each with valid FILE fixups. Records 0–23 match byte-for-byte. In 24–63, every primary is live and every mirror is unused. All forty differences survive normalization. Slots 16–23 were unused on both sides. These observations establish a concrete interoperability problem and identify informative targets for a paired native experiment. [Earlier measurements](ntfs-large-cluster-interoperability.md)

## Native Server 2025 results

Seven cleanly dismounted standalone images derive from one native format on Datacenter build 26100.33822, ntfs.sys 10.0.26100.1. All have 512/4096-byte sectors, 65,536-byte clusters, 1,024-byte FILE records, 4,096-byte index blocks and a 65,536-byte mirror with equal logical, initialized and allocated lengths. The two independent mount-only controls captured incidental writes. Measurements below concern the stored endpoints of this build and geometry.

| Evidence | Primary and mirror at clean dismount |
|---|---|
| Root, slot 5 | The chosen last-write time, 2001-02-03 04:05:06 UTC, appeared in resident standard information on both sides. All 1,024 bytes matched. Its control kept the format timestamp. |
| Security, slot 9 | After 512 distinct ACL updates, `$SDS` grew from 263,068 to 369,716 bytes, `$SII` reorganized, and the base FILE gained an attribute list. The serialized primary and mirror matched. Record 9 also changed and followed on the ordinary file's creation branch. |
| Security extension, slot 39 | The primary bitmap and FILE in-use flag changed. FILE 39 pointed to base 9, sequence 9. Five entries in 9's attribute list pointed back to 39, sequence 39, for `$SDH`/`$SII` index attributes. The mirror retained its original unused FILE with LSN zero. |
| Ordinary file, slot 38 | The seed allocated a resident three-byte file. On the overwrite child, the same full file ID and sequence 38 carried `AA BB CC` in place of `11 22 33`. Its control retained the old payload. The complete mirror stream stayed byte-identical on both children. |
| Mount activity above 23 | Both mount-only intervals changed primary used bytes in 30 (`$TxfLog`), 32 (`$Tops`), 33 (`$TxfLog.blf`) and 34 (first log container). All four were already live. Their mirror FILEs stayed unused and byte-identical to their source. |
| Slots 12–23 | Bitmap and FILE flags agreed on every image. Slots 12–15 were allocated unnamed records. Slots 16–23 were unused initialized records. Both copies had sequence equal to slot, LSN zero and USA tag one. No byte on either side changed on any edge. |
| Serialization | Raw deltas on every source/child edge came in aligned four-record groups. On the root edge, both copies of 4–7 changed in raw form and only 5 changed in normalized used bytes. Across six edges, 47 of 80 changed primary slot instances and 15 of 20 changed mirror instances differed only in fixup serialization. This fits 4 KiB group serialization. Endpoints cannot establish the kernel write unit, timing, ordering or atomicity. |

On all seven images, 0–23 and 40–63 matched byte-for-byte, and 24–39 differed in raw bytes. The outer equal region consisted of unused templates. At format even 38 and 39 differed from their unused mirrors in fixups alone. Direct workload/control comparisons and changes to actual attribute contents give the maintenance evidence.

## What this rules in and out

- **Four records only, the entire initialized span, or every allocated primary.** The changes at 5 and 9 contradict a four-record ceiling. The live changes above 23 with stale mirrors contradict copying every initialized slot or following every live primary. A policy that follows every segment of a selected metadata file also fails for `$Secure` at 39.
- **Contiguous prefixes of 16 or 24, or another bounded prefix.** Both proposed prefixes fit these workload endpoints. Under the specific assumption that every meaningful primary change within an exclusive bound N is mirrored, the changed slots establish `10 ≤ N ≤ 30` for this run. Nine is the highest meaningful inclusion and 30 the lowest meaningful exclusion. Serialization-only deltas through 11 provide additional evidence about group writes. The static divergences at 24–29 were already present at the first checkpoint.
- **Identity, allocation state and page selection.** Selective handling of particular base records, grouping around such records, or gating on whether the mirror slot was already in use also fit. Slot 39 rules out inheritance from a mirrored base alone. Allocation of an ordinary primary and changes to previously live high primaries were both observed. No operation changed a meaningful field of a live primary at 16–23. Matching bytes there cannot select between these explanations.

## Rationale for the adopted DiscUtils policy

Use the current journal recovery span as a conservative eligibility bound on supported ordinary layouts. With cluster size C and FILE size R, the nominal byte span is `max(4 × R, min(C, 16 × R))`. Limit it to complete records within the declared logical **and initialized** mirror data and its validated mapped allocation. On the measured layout this gives indices 0–15. A conventional four-record layout stays at four, including when four large FILEs occupy several clusters. The implementation rejects an unqualified destination before writing the primary FILE. Extending a short stream to make a record eligible would change the evidence and the layout.

Write the already serialized bytes of the eligible FILE when that primary record is written. Preserve the existing bootstrap path and stream mapping. A record-local update avoids rewriting unrelated slots, including the still-useful mirror of a damaged primary. Reproducing neighboring USA churn would add writes without an observed semantic requirement. Persistent replay has its own mirror-first barrier and retry behavior. Sharing a reviewed range calculation need not couple the two persistence paths.

The rationale for 16 combines the earlier interoperability failure, native updates at 5 and 9, Microsoft's reservation of the first 16, ntfs-3g's 16-record mount check and the existing recovery bound. Coverage of unexercised indices, including 12–15, is an engineering extrapolation. Widening the cap through 23 adds eight further unexercised slots. A targeted update at 5 and 9 alone would address the two observed misses but leave other records within the reader's checked range untreated. The clean captures provide no new reason to widen replay. Regression coverage now includes raw comparisons after changing 5 and 9, the higher ordinary and extension slots, a conventional four-record layout and interrupted replay. [Windows reservation](https://learn.microsoft.com/en-us/windows/win32/devnotes/master-file-table) · [Reader check](https://github.com/tuxera/ntfs-3g/blob/edge/libntfs-3g/volume.c) · [Recovery contract](ntfs-journal-replay-durability.md)

## Design of the final discriminating experiment

**Prioritize a real transition in 16–23 on the same Server 2025 geometry.** This is the interval where 16 and 24 give different predictions. Ordinary creation and security-index growth in the current run both allocated above it. The named native APIs used here let NTFS assign the FILE reference. A read-only query by ordinal can return a lower in-use reference, so verify the returned number, the offline bitmap and the FILE header. The cluster-space MFT zone and reserved FILE indices are distinct. [Windows FILE-record query](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-fsctl_get_ntfs_file_record) · [Windows MFT growth](https://learn.microsoft.com/en-us/windows/win32/fileio/master-file-table)

A targeted follow-up is one bounded space-pressure attempt on a private disposable copy of the format baseline. Use normal file allocation and many small resident creates, record their full file IDs, and inspect clean checkpoints as the primary MFT grows and ordinary free slots are consumed. The ntfs-3g allocator commentary reports older Windows use of emergency low records for small files on a full volume. Treat that as a lead. Linux ntfs3 separately reserves an MFT growth pool beginning at 16 when available and handles unnamed reserved records below it under pressure. These are independent implementations, not guarantees about this Windows build. [ntfs-3g allocation commentary](https://github.com/tuxera/ntfs-3g/blob/edge/libntfs-3g/mft.c) · [Linux ntfs3 allocator](https://github.com/torvalds/linux/blob/v6.12/fs/ntfs3/fsntfs.c) · [Linux record constants](https://github.com/torvalds/linux/blob/v6.12/fs/ntfs3/ntfs.h)

Stop at the first confirmed low-slot allocation or extension, the first disk-full refusal, or a predefined allocation/time budget. Preserve any clean pre/post allocation pair. If a normal live file appears in 16–23, seal its pre-workload image, fork a mount-only control and overwrite a known resident payload on its sibling. A followed meaningful change there contradicts a strict 16-slot prefix. A changed primary with a stale mirror contradicts an unconditional 24-slot prefix. The allocation edge and subsequent overwrite separately test initial mirror state. Releasing filler files as part of setup must precede the common pre-workload checkpoint.

For 12–15, controlled fragmentation and growth of the MFT's own run list is a plausible indirect stimulus. Only pursue it if a checkpoint shows new MFT extents or an attribute-list entry referring into the target interval. A real delta there tests the 16-record proposal but cannot separate 16 from 24 by itself. A reserved record with no name or a free slot offers no ordinary pathname to mutate. If the bounded attempt leaves these records untouched, record the result as inconclusive and proceed to review the conservative policy. Raw record edits and repair runs cannot establish ordinary native allocation behavior.

A single later repeat on **Server 2019**, with the same 512e/64 KiB geometry, measured FILE size and matched controls, would test whether the base/extension split and high-slot exclusions predate Server 2025. Verify the actual file IDs and extension relationship again. It would only address the boundary if that driver also produced a changed record in 16–23. The older-build repeat is secondary to the targeted same-build test.

### Server 2025 pressure workload and decision criteria

Start from the reviewed format image (SHA-256 `95fa6b114622b18e3122e1a2ed98e308bf265661b45e11439d7fbdb0d19cce39`). Its 64 KiB MFT has 64 FILEs, an eight-byte primary bitmap, 26 free ordinary slots at 38–63 and no MFT attribute list. A three-byte file can fit in a resident attribute, even when creating another directory entry or growing the MFT needs an additional cluster. The question is whether this allocator uses 16–23 under those conditions. The starting shape alone gives no answer.

Test-Fixtures commit `f13d63d` contains the entry point `tools/dataset/ntfs/Start-F19Pressure.ps1` and the runbook `tools/dataset/ntfs/pressure.md`. The workload creates sixteen small files, grows the first in bounded writes toward one available cluster, then resumes resident-size creates. After each create or filler increment it queries the live low records. The default limits are 1,000 MiB of filler, 512 files including the filler, 300 seconds, three new checkpoints and 3,584 MiB temporary host space. A capacity refusal or a limit ends allocation. The time limit governs starting new work. Flush, detach and offline verification can finish afterward. The committed format and the original format mount-only control supply the prior state and an incidental-mount comparison. Only a verified low ordinary target merits two more mounts, both from the same sealed pressure image.

| Clean observations to compare | Consequence for the decision |
|---|---|
| An allocated primary 16–23 gains the expected resident value, and the changed mirror reproduces its new used bytes | A strict exclusive bound of 16 fails for this observed transition. Check allocation and same-ID overwrite separately. Revisit eligibility before implementing. |
| A meaningful primary change at 16–23 leaves stale mirror contents | An unconditional 24-record prefix fails for that record and prior mirror state. A 16-record prefix and more selective policies remain possible. |
| A newly linked segment at 12–15 has the MFT base reference with the correct sequence, and the base attribute list refers back to its own sequence and attributes | A matching meaningful mirror change strengthens the case for maintaining higher reserved FILEs. A stale copy requires review of the proposed ordinary-write policy. Either result leaves 16 versus 24 unresolved on its own. |
| Only LSN, USA or slack differences, an unchanged meaningful target, an unverified extension, or budget/refusal before a suitable allocation | Record the stopping condition and low-slot comparisons. The existing evidence and interoperability rationale still justify proposing the conservative cap for approval. End this targeted investigation. |

Use the bitmap for primary allocation and decode the previous mirror FILE separately. Compare allocation against format and the earlier format control, then compare the seal to each child and the siblings directly. A partial mirror delta deserves field-level inspection. A disagreement between the live query, offline FILE, bitmap, file ID or reciprocal attribute-list references prevents a positive attribution. These endpoints can establish individual inclusions or exclusions. They cannot distinguish all identity, prior-allocation and ordinal policies or establish native write ordering.

### Verified pressure endpoint

Test-Fixtures commit `10023c8` archives the six original Windows JSON files, the per-record comparisons and the independent bitmap measurements under `dataset/ntfs/mft-mirror/windows-server-2025/512e-64k/pressure-26100.33822/`. The child hash and length matched its sealed receipt, the Linux probe reproduced its inspection, and ntfs-3g verified the raw and fixup-restored records and the primary bitmap. Clean dismount and journal status Clean were confirmed.

The allocator filled every ordinary slot from 38 through 63. The 27th CreateNew failed with ERROR_DISK_FULL (112). Windows reported 65,536 bytes available to the caller and 65 total free clusters. All 26 new primaries retained their original unused mirror templates. The MFT's data stream remained a single 65,536-byte cluster at LCN 5375. Its bitmap's logical and initialized lengths increased from 8 to 4,104 bytes in its existing single cluster at LCN 5374. All 4,096 appended bytes read as zero. The first eight bytes accounted for all 56 live FILEs. This was bitmap capacity growth within existing allocation.

The changed descriptors in FILE 0, directory attributes in FILE 5 and security attributes in FILE 9 were mirrored with exact raw equality. The earlier mount-only control leaves those workload deltas distinguishable from ordinary mount activity. Primary and mirror FILEs 12–23 stayed byte-identical to their source. No MFT extension appeared in 12–15. This final attempt supplies no evidence for choosing 16 over 24 as the Windows boundary. The near-full image remains outside the permanent dataset. Use the archived JSON and comparisons for ordinary review.

### Implementation decision and regression coverage

The accepted engineering contract follows.

1. In `MasterFileTable.WriteRecord`, compute the nominal bound above with checked geometry. For a qualified existing mirror take whole FILEs in the intersection of nominal, logical, initialized and validated physical storage. For example, 8 KiB clusters with 1 KiB FILEs give eight eligible indices. With 64 KiB clusters and 1 KiB FILEs the last eligible index is 15. A valid short stream or partial final FILE reduces the number of complete eligible records, down to zero. A write outside that span only updates the primary.
2. Qualify the unnamed mirror data and mapping before the first primary write that would rely on them. Validate declared lengths, real allocated extents, volume bounds, BPB mirror location and separation from primary storage. An allocated-length field alone cannot establish backing for a particular offset. For an established volume, fail a nominally eligible write explicitly if the mirror is missing or qualification encounters contradictory lengths, holes, overlap, an unsupported mapping or ambiguous storage. A well-formed short mirror is a separate, measurable case. Preserve the existing formatter/bootstrapping sequence while lookup or record 1 is being established.
3. Keep the existing single serialization and primary persistence behavior. Copy that buffer to the eligible mirror record at its existing offset. Preserve the stream lengths, allocation and all neighboring bytes. A new mirror, synthetic repair of an unrelated FILE or adjacent USA rewrites would each be a separate operation. Share pure range arithmetic with replay only if it preserves replay's stronger layout checks, mirror-first barriers, fallback and restart behavior.

| Regression location | Assertions and evidence |
|---|---|
| Ordinary CI, small formatted and constructed streams | Keep the formatter, label and 400-file growth tests. Reopen through the public filesystem path. Compare all four conventional mirror records raw. Exercise a cluster smaller than four FILEs, an intermediate eight-record span, the last included and first excluded indices at the cap, and a short stream ending partway through a FILE. Check lengths, mapped allocation, neighboring records and the exact serialized primary bytes. These boundaries define the DiscUtils contract. |
| Ordinary CI, unsuitable storage | Exercise unavailable lookup during bootstrap separately from missing record 1 on an established volume. Test partial initialization, impossible lengths and a hole or overlap at a destination that appears in range. For an eligible write rejected at validation, compare primary and mirror to their pre-write bytes. Keep existing interruption and retry tests for persistent replay, including the large-cluster tail from 16 onward. |
| Optional external dataset, private writable copies | Trigger real root timestamp and security base-record changes. Confirm meaningful fields changed in 5 and 9 before asserting raw primary/mirror equality. Exercise the seed overwrite with stable identity, and a metadata extension referencing 9. Compare mirror slots 38 and 39 to their pre-workload bytes and check every unrelated slot. The native fixtures establish these inclusions/exclusions. The untouched 12–23 templates are baseline measurements. Any future low-slot assertion should cite its specific pressure edge or be labeled an engineering choice. |
| Independent Linux interoperability | On a private copy repeat the original directory workload (create 180, delete 140, create 80, change root time). Cleanly close, require `ntfs-3g.probe --readwrite` exit 0, 120 surviving files via `ntfsls`, and `0a 14 1e` via `ntfscat` for `/crosscheck/f140`. Compare relevant raw FILEs as well. Run this with the optional dataset where tools and fixtures exist. |

### Final implementation review

On an established volume the writer requires an in-use base FILE 1 and one plain, nonresident unnamed data attribute with a contiguous mapping starting at the BPB mirror LCN. Relative LCN deltas can encode that mapping in several runs. Physical fragmentation and an attribute list are explicitly unsupported by this writer. Their presence alone does not establish NTFS corruption. Contradictory lengths or VCN coverage, an out-of-volume extent, overlap with mapped MFT storage, or a destination cluster marked free supply independent evidence of inconsistent metadata. The primary data must start at its BPB LCN. Validation covers the destination and mapped primary MFT attributes, without a volume-wide ownership scan. A well-formed short mirror reduces the number of eligible whole FILEs.

A nominally eligible write fails qualification before changing the target FILE's update sequence number or primary bytes when the required base FILE or storage is unavailable. The earlier stream-based writer wrote the primary first, then skipped the mirror if file lookup returned null. A write outside the nominal range bypasses mirror lookup. The formatter uses its existing pre-lookup bootstrap path. Within the nominal range validation examines the current mapping and the primary MFT extents and consults the allocation bitmap for each destination cluster. The cost can grow with MFT fragmentation. Reusing an earlier qualification would require tracking changes to these structures.

Primary cluster I/O and the fixed-position mirror write share the context's raw volume stream. With the default NTFS read cache enabled, a write goes through the block cache to the backing stream and updates resident cache blocks. The writer emits one serialized FILE buffer, retains the primary record-stream flush and writes the mirror before a recursive self-metadata update can serialize a later generation. The primary attribute stream's buffer flush supplies no device durability barrier. A failed backing write can still interrupt an ordinary update between copies. Replay continues to qualify recovery storage separately and use its existing mirror-first durable ordering, fallback and restart behavior.

The synthetic regression cases persist actual mapping pairs and a resident attribute list on a private volume and reopen it cold. They cover a physically relocated, allocated tail, three adjacent runs of two, three and three clusters, inconsistent final VCN, and a completely erased FILE 1. On the four-record layout, an erased mirror FILE rejects a write to record 3 and allows a primary write to record 5. The accepted multi-run write also reads back through an already-open mirror stream. The tests check update sequence numbers, allocation bitmap, mirror stream contents and the FILE containing the lengths and mapping pairs. These cases specify DiscUtils behavior. Native measurements remain as recorded above.

[Ordinary and native-fixture regressions](../Tests/LibraryTests/Ntfs/MftMirrorTest.cs) exercise a root timestamp, growth of the on-record security data descriptor, a stable-ID overwrite at 38 and a real change to the resident security-ID allocation bitmap in extension FILE 39. The optional native cases open the VHDX read-only and use an in-memory writable overlay. Invalid destinations fail before the target FILE's update-sequence number advances. The [Linux interoperability regression](../Tests/LibraryTests/Ntfs/Ntfs3gMirrorTest.cs) uses the small in-tree Windows sample and skips when the independent tools are unavailable.

On private copies of all three original large-cluster layouts the pre-correction workload reproduced exit 13 at FILE 5. The corrected probe returned 0 on each. ntfsls enumerated exactly the 120 expected files, ntfscat returned `0a 14 1e` for `/crosscheck/f140`, and the raw primary/mirror pairs at 0, 5 and 9 matched. The 512-byte-sector Windows and mkntfs samples have 1,024-byte FILEs. The 4Kn mkntfs sample has 4,096-byte FILEs. [Original measurements](ntfs-large-cluster-interoperability.md)

### Verification of the correction

Implementation and regression tests are in DiscUtils `a7af7480`. The NTFS library built on Linux for net46, net48, netstandard2.0, netstandard2.1, net8.0, net9.0, net10.0 and net11.0. LibraryTests built for all four of its declared targets. With the optional native fixtures enabled, 686 selected cases passed on .NET 10 and 686 on .NET 11, with zero skipped. Each run included 572 NTFS cases (365 journal cases), shared filesystem operations and partitioned disk builder tests.

The replay-and-directory workload also passed the ntfs-3g read-write probe and payload check using the net8.0 and net9.0 binaries on their respective runtimes, and each .NET Standard binary on .NET 9 with its declared runtime dependencies. The net46 and net48 builds were compile-checked. This host had no .NET Framework runtime for execution.

From the DiscUtils checkout with restored dependencies and the local native fixtures:

~~~bash
dotnet build Library/DiscUtils.Ntfs --no-restore -c Debug
dotnet build Tests/LibraryTests --no-restore -c Debug
export DISCUTILS_DATASET=/home/olof/src/Test-Fixtures/dataset
filter='FullyQualifiedName~LibraryTests.Ntfs|FullyQualifiedName~LibraryTests.DiscFileSystem|FullyQualifiedName~LibraryTests.FileSystemManager|FullyQualifiedName~LibraryTests.Partitions.BiosPartitionedDiskBuilderTest'
for tfm in net10.0 net11.0; do
    dotnet test Tests/LibraryTests --no-build -c Debug -f "$tfm" --filter "$filter"
done
~~~

### Final local verification

At reviewed baseline `744d7990`, complete LibraryTests passed 1,158 and skipped 18 on each Linux runtime. At `0e4a7a30`, all original cases retained their outcomes and the six added cases passed. Both native-fixture cases and the optional ntfs-3g test ran.

| Project | Runtime | Passed | Failed | Skipped |
|---|---|---:|---:|---:|
| LibraryTests | .NET 10.0.15 | 1,164 | 0 | 18 |
| LibraryTests | .NET 11.0.0 | 1,164 | 0 | 18 |
| RegistrationTests | .NET 10.0.15 and 11.0.0, each | 19 | 0 | 0 |
| SourceGeneratorTests | .NET 11.0.0 | 21 | 0 | 0 |

All 18 skips use the Windows-only native compression API (nine LZNT1, three Xpress and six XpressHuff cases). SDK 11.0.100 compiled all eight NTFS targets and all four LibraryTests targets. The compatibility harness ran net8.0 on 8.0.31, net9.0 on 9.0.20 and both .NET Standard assemblies on 9.0.20. The net46 and net48 assemblies received compilation verification on Linux. Rebuilding the unchanged Streams project can emit its existing CS1574 XML documentation warning for `SparseStream.Flush()`.

~~~bash
dotnet build Library/DiscUtils.Ntfs --no-restore -c Debug
dotnet build Tests/LibraryTests --no-restore -c Debug
export DISCUTILS_DATASET=/home/olof/src/Test-Fixtures/dataset
results=/tmp/F19-final-review
for tf in net10.0 net11.0; do
    dotnet test Tests/LibraryTests -c Debug -f "$tf" --no-build \
        --logger "trx;LogFileName=LibraryTests-$tf.trx" --results-directory "$results"
    dotnet test Tests/RegistrationTests -c Debug -f "$tf" --no-restore \
        --logger "trx;LogFileName=RegistrationTests-$tf.trx" --results-directory "$results"
done
dotnet test Tests/SourceGeneratorTests -c Debug -f net11.0 --no-restore \
    --logger 'trx;LogFileName=SourceGeneratorTests-net11.0.trx' --results-directory "$results"
~~~

The three private-image reruns recorded every raw slot on both sides before and after the directory workload. ntfs-3g located both data runs, accepted each image for read-write mounting, enumerated exactly f140–f259 and returned `0a 14 1e` for f140. Only mirror slots 0, 5 and 9 changed and their final bytes matched the primaries. The Windows and 512-byte-sector mkntfs volumes preserved the other 61 slots. The 4Kn mkntfs volume preserved the other 13. All three source digests survived the rerun.

### Native Windows interoperability acceptance

Windows Server 2025 (OS 10.0.26100.0) successfully mounted the standalone VHDX produced by DiscUtils `0e4a7a30181f4dd1906cf0c0b3253eddfa151a66`. The directory workload included a protected DACL on f140. Both the read-only and writable phases verified all 120 expected file hashes and reported the expected f140 security descriptor and root last-write time (2001-02-03 04:05:06 UTC). Windows completed a native write, read and delete. Dirty flags were zero before the workload and before dismount in both phases, both dismounts succeeded, and the exported reference retained its SHA-256.

Read-only inspection of the returned working image found a clean journal with zero redo or undo records. The exported partition passed the ntfs-3g read-write probe, contained exactly the 120 expected files and matched all payload hashes. The stored root timestamp and f140 descriptor matched the manifest, and FILEs 0, 5 and 9 still matched their mirrors byte-for-byte. This completes the native acceptance check for the DiscUtils-written specimen.

Test-Fixtures commit `ebda633` contains the generation procedure and expected manifest under `tools/dataset/ntfs/acceptance/`. Commit `cb217c1` archives the original Windows reports, image hashes and Linux verification measurements under `dataset/ntfs/mft-mirror/windows-server-2025/512e-64k/acceptance-0e4a7a30/`.

## Provenance and verification

In the existing Test-Fixtures checkout, `a3f69e5` archives the images and original sidecars. `2528bfb` contains the measurements, six source/child and four direct control/workload comparisons. The generator and Windows inspector were prepared at `eed52f2`. Retrieve the detailed table, checksums and reproduction commands locally from either research branch with:

~~~bash
git -C ../Test-Fixtures show 2528bfb:dataset/ntfs/mft-mirror/windows-server-2025/512e-64k/results-26100.33822.md
~~~

Both the received and archived copies passed length, SHA-256, lineage, volume identity, geometry and journal checks. Linux reproduced all Windows inspection JSON values. Independent ntfs-3g 2022.10.3 checked all 448 primary/mirror pairs against raw mapped bytes, fixup-restored streams and the primary MFT bitmap. Additional stream reads confirmed the resident payloads, security descriptors' SID encodings, and both directions of the extension link. All seven committed LFS pointers and their local objects matched the capture SHA-256 values. These checks describe the original seven-image investigation.
