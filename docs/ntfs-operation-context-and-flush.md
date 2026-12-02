# NTFS operation timestamps and asynchronous file flush

## Which updates share a timestamp?

A logical NTFS operation samples UTC once for the MFT change time. When the file is dirty, both the standard-information writer and the filename updater consult that operation. Creation, access and modification times follow their existing rules. The formatter uses its own mount context during bootstrap. [Operation context](../Library/DiscUtils.Ntfs/NtfsTransaction.cs) · [Metadata writers](../Library/DiscUtils.Ntfs/File.cs)

Each `NtfsContext` owns a distinct identity object. An immutable operation holds only this object and the timestamp, so a captured operation can outlive its scope without keeping the filesystem or disk stream alive. An `AsyncLocal` carries the active operation across an await. Entering the active mount reuses the operation. Entering another mount installs a fresh operation and lexical disposal restores the previous binding, including during exception and cancellation unwinding. Thus A → B → A creates three operations, and unwinding restores B and then the original A. A metadata writer consults the active operation only when the mount identities match. [Mount identity](../Library/DiscUtils.Ntfs/NtfsContext.cs)

A child task started inside the scope inherits its immutable timestamp, even if it runs after the parent's scope exits. Rebinding in one execution context leaves its siblings' bindings intact. Independently initiated operations start with their caller's binding. Filesystems and streams retain their existing concurrency limits. A timestamp scope provides neither locking nor rollback. [Context regressions](../Tests/LibraryTests/Ntfs/OperationContextTest.cs)

The public directory, file and filesystem-entry iterators perform lazy lookups. Keep operation scopes inside individual steps if a future step needs one. A consumer can run arbitrary code, stop early, or resume the enumerator in another execution context after any yield. [Enumeration](../Library/DiscUtils.Ntfs/NtfsFileSystem.cs)

## When does FlushAsync publish metadata?

On a writable mount, `NtfsFileStream.FlushAsync` validates the handle and returns a canceled task carrying the caller's token if cancellation has already been requested. It then enters the file's mount scope and awaits the ordinary inner flush with that token. A fault or cancellation from the inner flush leaves publication pending. On success it completes the same synchronous metadata update as `Flush`, even if the token has since been canceled. [File stream](../Library/DiscUtils.Ntfs/NtfsFileStream.cs)

A dirty handle updates modification and access times. A clean handle updates access time and preserves modification time. Both refresh the opening filename, its parent index entry and the file's MFT record. Directory sizes describe the unnamed data stream, including when a named stream was open. The handle clears its dirty flag after publication completes. Pre-close remount tests confirm retry after a write rejected before acceptance at the first metadata write, the parent record or the child record. Recovery after a partially accepted multi-record write remains unqualified. [Flush regressions](../Tests/LibraryTests/Ntfs/AsyncFlushTest.cs)

An independent reader of a backing-image snapshot can observe published metadata. Persistence across power loss depends on the backing storage and its durability barriers. Persistent journal replay has a separate write and flush order. [Replay durability](ntfs-journal-replay-durability.md)
