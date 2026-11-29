# Overfin's Jellyfin plugin

The companion plugin of [Overfin](https://github.com/Overfin/server): a few
routes under `/Overfin/` on Overfin's own Jellyfin, where Jellyfin's API falls
short. Overfin installs it itself, with the Jellyfin it's built for; nobody
installs it by hand, and it answers no one but Overfin.

What it does:

- `GET /Overfin/Info`: its version and Jellyfin's.
- `GET /Overfin/Subtitles/{item}/{source}/{index}?from=&to=`: one subtitle
  track between two times (seconds, at most ten minutes), read from that
  point of the file instead of the whole file: text as WebVTT, pictures
  (PGS) copied as they are. Matroska and WebM files are read from their own
  index by the plugin, which stops at the stretch's end whatever the track
  (ffmpeg can't, on a track with few lines); other files go through
  Jellyfin's ffmpeg.

- `GET /Overfin/Frame/{item}/{source}?at=`: one frame of a video at a
  moment, as a JPEG at most 1920 pixels wide, HDR mapped to standard range
  with Jellyfin's own tone mapping: for episodes TMDB has no picture for.

- `GET /Overfin/Items?after=&limit=` (or `?ids=`): the library's films,
  series, seasons and episodes as Overfin's index keeps them, by ID, so
  pages never shift. Never a path: a film's file and folder names, a
  series' folder name, an episode's file name.
  Films and episodes read by `ids` come with their media segments (skip
  markers), by version; pages by `after` leave them out.
- `GET /Overfin/Segments?after=&limit=`: every film's and episode's media
  segments, by version, by ID, those with none included. Apart from the
  index's pages because they cost the most to read.
- `GET /Overfin/Changes?generation=&since=`: Jellyfin's own library events
  (added, changed, removed), numbered, kept in memory: a new generation at
  each start, when Overfin reads the library again. Items whose media
  segments changed are in it too, once a task that makes them ends
  (Jellyfin's segment scan, Intro Skipper's), against what Overfin's
  last reading of segments found.
- `GET /Overfin/Encoders`: what this Jellyfin encodes now (codecs, on a GPU
  or not, tone mapping or not).
- `POST /Overfin/Deliveries`: a remux or a transcode made by Jellyfin's own
  HLS for Overfin's order (Jellyfin's IDs and closed values: segments, the
  picture copied or converted, the audio stream copied or converted, where
  to start). It answers once Jellyfin made the first segment, with the
  delivery's ID, what Jellyfin really made (read from its ffmpeg command
  line) and its media playlist; a delivery made otherwise than ordered is
  stopped and refused (409, a closed code).
  `POST /Overfin/Deliveries/{id}/Ping` keeps one alive (a paused player);
  `DELETE /Overfin/Deliveries/{id}` stops one, `DELETE /Overfin/Deliveries`
  all. One with neither a segment read nor a ping for two minutes is
  stopped.

## Building

It's built against Jellyfin's own packages, at the version of the Jellyfin it
goes with (12.2.0 today), on .NET 10:

```sh
dotnet test tests/Overfin.Jellyfin.Tests
dotnet build -c Release src/Overfin.Jellyfin
```

## How it's made

The maintainer of Overfin's Jellyfin plugin defines its product vision,
architecture, security model and engineering rules, and retains authority
over design decisions. Claude (Anthropic's AI) writes most of the code
within those rules. Claude's commits carry a `Co-Authored-By: Claude`
trailer. The code is checked by its automated tests and the rules in
[SECURITY.md](SECURITY.md). It hasn't had an independent security review
yet.

## License

GPL-3.0 (it's built against Jellyfin's GPL assemblies). Overfin itself is MIT:
it talks to the plugin over HTTP only. The plugin is written from Jellyfin's
plugin interfaces only, with no code copied from Jellyfin or other plugins.
