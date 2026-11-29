# Security

The plugin runs inside Jellyfin, with all of Jellyfin's rights, so it keeps to
these rules. A change that breaks one is a bug. Overfin's own rules are in its
[SECURITY.md](https://github.com/Overfin/server/blob/main/SECURITY.md).

1. Every `/Overfin/` route is for Overfin alone. Only an API key whose
   token's SHA-256 is the one Overfin set in the plugin's configuration gets
   in, compared in constant time; anyone else (another administrator, a
   user, no one signed in) gets a bare 404, as an unknown route does. That
   check runs first, before the request is read: a malformed request from
   anyone else is a 404 too. Until Overfin sets it, no one gets in.
2. The plugin only reads: it never changes an item, a user, a setting or a
   file, and never writes into media folders.
   - Exception: for Overfin's deliveries (rule 8) it starts, keeps alive
     and stops Jellyfin's own transcodes, and deletes what is left of
     their files in Jellyfin's transcode folder only, by the names Jellyfin
     gave them.
3. It calls nothing on the network.
   - Exception: a delivery's start asks Jellyfin itself, on its own
     loopback address, for the delivery's media playlist and first
     segment, with the key Overfin's request carried (no other
     credential), following no redirect.
4. Its answers carry only what each route says: no paths and no user data;
   file and folder names only from the index's route (a film's file and
   folder, a series' folder, an episode's file). A delivery's answer is its ID, closed values
   and Jellyfin's media playlist (segment addresses relative to Jellyfin's
   own route, no key in them).
5. It's built from source into Overfin's backend image, at the commit Overfin
   pins (checked after the checkout), with its dependencies pinned; Overfin
   checks at start that the plugin's version is the one it ships.
6. It runs only Jellyfin's own ffmpeg, without a shell, with fixed
   arguments: the item, version and track by Jellyfin's IDs, times as numbers
   it checked, the path Jellyfin keeps for the file, always read as a file.
   Never a URL, and nothing else from a request; ffmpeg may open nothing but
   files (`-protocol_whitelist file`), so a file that names URLs (a playlist
   posing as subtitles) is never fetched. Only files on disk: a track
   Jellyfin marks as from the network is refused. Each run has a 30-second
   time limit and an output size limit (5 MB of text, 64 MB of pictures), and
   at most four run at once.
7. It reads Matroska and WebM files itself only to find a stretch of
   subtitles, read only. Every size is checked against the element that holds
   it and against fixed limits: 16 MB for the file's headers, 64 MB for its
   index, 4 MB for a subtitle block (16 MB once uncompressed), 4 GB walked for
   one stretch, and the stretch's output limit (rule 6) for all the blocks it
   keeps, counted as they're read. No element may be larger than what's left
   of the file, and nothing is allocated for a size the file only claims. It
   runs within the same time limit and four-at-once as ffmpeg
   (rule 6). Anything it doesn't expect, it leaves to ffmpeg.
8. Deliveries take Jellyfin's IDs and closed values only: segments `ts` or
   `mp4`; a picture copied or converted to h264, hevc or av1, 144 to 4320
   lines, 0.1 to 200 Mb/s, tone mapped or not; an audio stream by index,
   copied or converted to aac, ac3, eac3, mp3, opus or flac, 1 to 8
   channels; a start time. Only a film's or an episode's file on disk. The
   ffmpeg arguments are Jellyfin's own, which Jellyfin builds from those
   values; the plugin reads them when ffmpeg starts and at each restart (a
   seek), and stops a delivery made otherwise than ordered (another codec,
   size, bitrate above the one ordered, tone mapping, audio stream,
   channels or segments), answering a closed code. At most 32 run at once.
   A delivery with neither a segment read nor a ping for two minutes is
   stopped (its watchdog); every one is stopped when Overfin asks (at its
   start) and when Jellyfin stops. Deliveries are kept in memory only.

## Reporting a vulnerability

Please report it privately, through this repository's **Security** tab
(*Report a vulnerability*), not in a public issue.
