# MediaDash on NAS and packaged Jellyfin installs

MediaDash runs inside the Jellyfin server, not the phone, TV, or desktop client. Paths and permissions in the dashboard are the ones available to the Jellyfin service account inside that process or container. Playing a file is not proof that Jellyfin may write, rename, recycle, or restore it.

| Deployment | What to verify |
| --- | --- |
| Synology Container Manager | Use the container's library paths, for example `/media`, and persist both configuration and cache outside the container. Give the Jellyfin container identity only the necessary volume access. |
| Native SynoCommunity package | Use the package's Jellyfin service identity (normally `sc-jellyfin`), package data volume, and its playback/transcoding settings. A Container Manager result does not verify a native-package deployment. |
| TrueNAS app or custom Docker | Verify the app's actual configured service identity and dataset ACL. Sibling datasets on the same pool can still be separate filesystems for rename/recycle operations. |
| Official Docker, LinuxServer, or LXC | Verify the effective process identity, mounted library/output paths, and exposed devices. Use deployment-specific UID/GID mappings, not broad write permissions or privileged containers. |
| Windows UNC, Linux-mounted SMB/NFS | Check access as the noninteractive Jellyfin service account. Use a writable, verified same-filesystem recycle location; a host-local bin is not a safe replacement for a recycle root on a remote share. If a share is unavailable or its identity cannot be verified, do not override the refusal; reconnect the intended share and preview again. |

## FFmpeg, hardware, and performance

- Check the versions of Jellyfin's configured FFmpeg and FFprobe in MediaDash's environment report. A version not verified may mean the executable is unavailable or the check timed out, not that the media is corrupt.
- A listed hardware encoder is compiled into FFmpeg, not proof that an appropriate device is visible, the service can use it, the correct driver is loaded, or the requested codec works. Verify a small synthetic encode in the intended environment before scheduling jobs.
- When hardware encoding is requested, MediaDash will not silently retry a re-encode on CPU. Turn on **Allow software encoding fallback** only if the server can handle that load; otherwise fix Jellyfin's hardware configuration or deliberately select software encoding. An encoder error will not cause MediaDash to displace the original file.
- On small devices, enable **Low system impact**, schedule heavy work outside playback hours, and start with a small library. The media-process limit is one in low-impact mode and two otherwise; this does not guarantee a specific CPU or memory usage.
- Missing SMART readings or absent devices inside a container are not evidence of a failed disk. Monitoring is optional; leave access restricted and check drive health in the NAS's own administration interface.

Start with an explicitly disposable test folder, preview the operation, repair and rescan, then restore and verify the original before enabling automatic writes. Hardware and filesystem behavior depends on the exact Jellyfin build, plugin build, CPU architecture, permissions and mount topology. No specific device is certified solely by a successful Docker startup or unit test.
