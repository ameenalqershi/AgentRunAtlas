
### Darwin kernel flag compatibility (SEC-01 qualification)

The macOS 15 Intel runner exposed two valid-file opens rejected by fstatat. Apple XNU
11417.140.69 (bsd/vfs/vfs_syscalls.c, fstatat/fstatat64) rejects AT_RESOLVE_BENEATH,
and its fcntl.h does not define O_UNIQUE. XNU 12377.1.9 adds both flags.
On macOS 15.4+, the pre-open metadata lookup uses validated relative segments and
AT_SYMLINK_NOFOLLOW_ANY; the actual read-only open retains O_RESOLVE_BENEATH
and O_NOFOLLOW_ANY, followed by identity, regular-file and single-link validation
before returning the stream. On macOS 26+, additionally use AT_RESOLVE_BENEATH
and O_UNIQUE. The older kernel cannot promise the same atomic single-link-at-open
check; transient hard-link/ABA mutation is not independently ruled out. Privileged
mount/device mutation remains outside the boundary. No unconstrained open fallback.
Qualification of the changed implementation requires real Intel and ARM CI.
