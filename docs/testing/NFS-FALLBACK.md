# Experimental NFS regular-file moves (PR #107)

The reported problem is real: certain Longhorn and NFS servers reject Linux's
`renameat2(RENAME_NOREPLACE)`, even for an otherwise permitted move. The contributor
verified normal fixes on Longhorn. The original PR retried with an ordinary
rename to the public destination after checking it was absent; a concurrent
writer can create a file during that gap and be overwritten.

The revised path is deliberately narrow:

- Keep the native no-replace operation as the first choice on every filesystem.
- Use the NFS path only for supported error codes on an independently identified
  NFS/NFS4 mount. The regular source and both parents must resolve to the same
  mount; unknown, symlink and directory cases retain their safe refusal.
- Create a private, exclusive holding directory with a durable intent. Pin the
  source inode; publish a hard link with an atomic no-overwrite primitive. Never
  perform a plain rename to the public destination, and never unlink a public
  source or destination. Capture the source name into the private holding
  directory, recheck both objects, then unlink only the verified private link.
- On an uncertain reply or interruption, preserve all surviving paths. The
  pending hidden `.mediadash-nfs-hold-*` folder is not ordinary library content.
  Subsequent fallbacks in those directories stop for review rather than
  guessing. Do not repeatedly approve a refused move while a hold is present.

The test suite forces the unsupported-filesystem path on owned Linux files,
including concurrent destination creation, foreign symlink collision, changes
to the source, interruption after linking or holding the original, destination
loss, and a reverse move. These are local syscall checks, **not** certification
on NFS. Real Longhorn/NFS v3/v4 testing is requested from beta users on
disposable copies; actual support depends on server hardlink, permission,
identity, mount and durability behavior. Directory moves requiring unsupported
no-replace semantics are not converted into copy/delete or overwrite.

## If a beta move stops for review

Stop the relevant scan/fixer first. Keep the original path, destination and
the indicated hidden recovery folder unchanged. The folder's
`.mediadash-nfs-intent.json` records the original name, target and holding
location; `payload` may be the only surviving copy. Check both paths before
retrying anything. Include sanitized diagnostics and server/mount versions
in the report. Never clear a hold or recycle journal simply to make the error
disappear. A human must review ownership and byte identity before deciding
which survivor to restore or remove.

Fresh live host/NAS acceptance remains required before a stable release.
