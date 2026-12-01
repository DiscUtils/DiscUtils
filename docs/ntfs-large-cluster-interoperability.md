# NTFS large-cluster interoperability measurements

PR #107 tested directory growth on a private copy of the Windows-formatted
`journal-s64k.ntfs.gz` fixture after journal replay, and on two fresh volumes
formatted by mkntfs 2022.10.3. All three used 64 KiB clusters and 4 KiB
index blocks. The Windows volume used 512-byte logical sectors. The mkntfs
volumes used 512-byte and 4096-byte logical sectors.

The BPB size code was −12 (4096 bytes). The index root stored 8 VCN units
per block, including on the 4Kn mkntfs volume. For bitmap bit `i`, the
child entry addresses VCN `8 * i`, the INDX header records the same VCN,
and the block starts at byte `4096 * i` in the index allocation stream.

## MFT mirror observations

The following comparisons used the baseline images before the directory
workload. The logical, initialized and allocated lengths of the mirror
were equal on each image.

| Image | Cluster size | MFT record size | Mirror length | Byte-identical primary and mirror records |
|---|---:|---:|---:|---|
| Windows `s4kn` and `x4k-a` | 4 KiB | 1 KiB | 4 KiB | 0–3 of 4 |
| Windows `s64k` | 64 KiB | 1 KiB | 64 KiB | 0–23 of 64 |
| mkntfs, 512-byte sectors | 64 KiB | 1 KiB | 64 KiB | 0–63 of 64 |
| mkntfs, 4096-byte sectors | 64 KiB | 4 KiB | 64 KiB | 0–15 of 16 |

On each large-cluster image, DiscUtils created 180 files, deleted 140,
created 80 more and updated the root directory timestamp. The ntfs-3g
read-write probe returned 0 before the workload and 13 afterward, reporting
a mismatch at MFT record 5. On separate control copies, copying primary
records 5 and 9 into their mirror slots was the only change. The probe then
returned 0, `ntfsls` found all 120 expected files, and `ntfscat` read the
expected bytes `0a 14 1e` from `/crosscheck/f140`.

These are userspace checks on Linux. Which higher-numbered mirror records
Windows updates during ordinary writes remains open for F19. A baseline
match can persist from formatting until a record changes.
