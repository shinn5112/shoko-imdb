# Shoko IMDb metadata

Work in progress for Shoko Server 6. The plugin supports manual and automatic
series and movie linking, with titles, genres, ratings and episodes. IMDb
does not supply artwork, overviews or exact dates in these datasets.

The index reads IMDb's gzipped non-commercial datasets, retaining titles with
the Animation genre, explicitly supplied title IDs, and episodes belonging to
those titles. This is a candidate filter, not an anime classifier: it includes
non-anime and can miss anime without the Animation genre. Episode numbers
missing from IMDb remain missing in the index. Shoko requires an episode
number, so the provider assigns numbers starting at 1,000,000,000 to those
episodes and logs the IMDb ID and synthetic number. These numbers are retained
on refresh where possible, and unnumbered episodes are excluded from automatic
episode-match suggestions.

IMDb's datasets are for personal, non-commercial use under its terms. Users
must verify that their use complies with
[IMDb's conditions](https://help.imdb.com/article/imdb/general-information/can-i-use-imdb-data-in-my-software/G5JTRESSHJBBHTGX).
The datasets and generated indexes must not be included in plugin releases.

Information courtesy of IMDb (https://www.imdb.com). Used with permission.

## Automatic updates and matching

After Shoko starts, the plugin downloads the four official datasets and builds
an index if one does not exist. It updates the index weekly, based on the
index file's last modification time, so restarting Shoko does not trigger a
new download. The four downloads were approximately 822 MB compressed when
checked and their size changes over time. Allow additional temporary disk
space for all downloads and both the old and new index, as well as time and
CPU for the import.

Set `SHOKO_IMDB_AUTO_UPDATE=false` in Shoko's environment to disable downloads,
rebuilding and the plugin's bulk refresh/search scheduling. Restart Shoko after
changing it. Invalid values disable updates and produce an error in the Shoko
log. Failed updates leave the existing index in place and retry after six
hours; errors are logged. Do not run the manual importer concurrently with
the automatic updater. Existing explicitly imported non-Animation titles and
stored IMDb series and movies are retained on automatic rebuilds. If a
retained title disappears from IMDb's datasets, the rebuild fails instead of
silently dropping it.

IMDb's episode dataset can reference episodes absent from its title dataset.
Those episodes are skipped and their count is reported in the log (or on
standard error for manual imports). Previously stored episodes are protected
from deletion by the series refresh check described below.

Once an index is available, the plugin queues refreshes of linked IMDb entries
and asks Shoko to search unlinked anime, subject to Shoko's auto-link setting.
IMDb auto-linking is enabled by default on first registration; existing admin
settings are preserved. Enable it in Shoko's metadata provider settings if it
was previously disabled. Restricted anime are excluded unless the source's
restricted auto-link setting is enabled; this also applies to previews and
user-requested automatic searches. They can still be linked manually.
Shoko does not replace existing links during bulk
automatic searches; a user-requested replacing search can replace them.

Matching first uses a single unambiguous IMDb ID already indexed and named by
AniDB or another linked source. Otherwise it only links a TV series or movie
when at least one title of four or more characters matches exactly, the
release year matches, and the index contains exactly one candidate across all
titles. Ambiguous or incomplete matches are left for manual linking. This
does not establish that an IMDb title is anime, and some correct matches will
be missed. Cross-source IDs for titles outside the index must first be added
with the manual importer.

## Identifying files (release provider)

The plugin also ships an **IMDb** release provider that can identify unrecognized
files by file name. It is disabled by default: enable it under Shoko's release
provider settings and set its priority (it defers to later providers, so AniDB
can still override it).

Matching is deliberately conservative and uses only the local index:

- Episodes: `Title - S01E02`, `Title 1x02` or `Title - 02` (absolute numbers work only
  when the series has a single numbered season). The title must match exactly one
  IMDb series (primary, original or alternative title) and exactly one numbered episode.
- Movies: the title and a year, e.g. `Title (2021)`, must match exactly one movie.
- Multi-episode files, ambiguous titles and IMDb episodes without numbers are left alone.

Files matched this way are linked only to IMDb entries, not AniDB, so AniDB-specific
features do not apply to them. Metadata for matched series and movies is fetched after the match.

## Container build and tests

With Podman installed, run:

```sh
podman build -t shoko-imdb-build -f Containerfile .
podman run --rm --userns=keep-id -v "$PWD:/workspace:Z" shoko-imdb-build dotnet build Shoko.Plugin.Imdb.csproj -c Release
podman run --rm --userns=keep-id -v "$PWD:/workspace:Z" shoko-imdb-build dotnet test tests/Shoko.Plugin.Imdb.Tests.csproj -c Release
```

The .NET SDK runs in the container; it is not required on the host. The tests
use small fictional datasets and do not download IMDb data.

## Packaging

Build the container above, then run `bash tools/package.sh`. It runs the tests,
builds into a clean temporary directory and creates
`dist/shoko-imdb-<version>.zip` and a matching `.sha256` file. Packaging
requires Podman, `zip`, `unzip`, and `sha256sum` on the build host. The
archive contains the plugin build output, not IMDb data or an index. It is for
manual installation; the source-branch manifest is only a stub.

## Publishing a GitHub release

After this project is pushed to GitHub, CI builds and tests it in the SDK
container on pushes and pull requests. To publish a stable release:

1. Update `Version` in `Shoko.Plugin.Imdb.csproj`, push it to the default
   branch, and ensure CI passes.
2. Publish a GitHub release tagged `v<version>` at that commit, for example
   `v0.1.0`. Prereleases are not published by this workflow.
3. The release workflow tests and packages with the pinned `shoko-build`,
   uploads the ZIP to the release, then publishes the manifest on a
   `metadata` branch. It creates that branch on the first successful release.

The workflow requires GitHub Actions to have `contents: write` permission and
to be allowed to push to `metadata`. Existing published versions and assets
are not overwritten. If upload succeeded but publishing the manifest failed,
check the workflow log and remove the unadvertised release asset before
retrying; never remove or replace an asset already listed in the manifest.

Once published, add this raw manifest URL in Shoko's **Settings > Plugin
Management > Repositories**, replacing `OWNER` and `REPOSITORY`:

```text
https://raw.githubusercontent.com/OWNER/REPOSITORY/metadata/manifest.json
```

The Shoko server must be able to download both the manifest and release asset
without authentication. The manifest contains plugin metadata and the ZIP's
checksum, never IMDb datasets or an index.

## Importing datasets

Obtain `title.basics.tsv.gz`, `title.episode.tsv.gz`, `title.ratings.tsv.gz`
and `title.akas.tsv.gz` from [IMDb](https://datasets.imdbws.com/) and place
them in one directory. The full downloads are large. To include titles not
tagged Animation, create a UTF-8 text file with one IMDb title ID per line;
blank lines and lines beginning with `#` are ignored. Keep this file when
manually rebuilding the index, or those extra titles will disappear from it.

Build the container above, then substitute absolute host paths for the two
directories below. The optional last argument points to the ID file inside
the index directory; omit it if no extra IDs are needed.

```sh
podman run --rm --userns=keep-id \
  -v "$PWD:/workspace:Z" \
  -v "/absolute/path/to/datasets:/datasets:ro" \
  -v "/absolute/path/to/index-directory:/index:Z" \
  shoko-imdb-build dotnet run --project tools/Import/Shoko.Plugin.Imdb.Import.csproj \
  -c Release -- /datasets /index/imdb.db /index/title-ids.txt
```

The importer builds a replacement separately and only moves it into place on
success. To update manually, obtain fresh datasets and rerun it. Stop Shoko
while manually replacing the index for cross-platform compatibility.

## Installing on Shoko Server 6

Back up Shoko's configuration and database before installing this experimental
plugin. Copy the archive and checksum to the server and verify them, replacing
`0.1.0` below with the packaged version:

```sh
sha256sum -c shoko-imdb-0.1.0.zip.sha256
```

Stop Shoko, then extract the archive into its own **new** directory under
`SHOKO_HOME/plugins`, for example:

```sh
mkdir "$SHOKO_HOME/plugins/imdb"
unzip shoko-imdb-0.1.0.zip -d "$SHOKO_HOME/plugins/imdb"
```

Ensure the files are readable by the Shoko process. For an upgrade, move the
previous IMDb plugin directory aside outside `plugins` first; do not leave two
copies loaded. Keep that backup for rollback, and restart Shoko after
installation. If Shoko runs in a container, install into its persistent Shoko
home on the host or a mounted volume, not the container's writable layer.

Automatic downloading starts after Shoko has finished startup. Set
`SHOKO_IMDB_AUTO_UPDATE=false` before starting if you want to install without
downloading. Alternatively, set `SHOKO_IMDB_INDEX_PATH` to an existing index's
absolute path. For a container, that path must be visible inside the container.
Without the variable, the index is stored at
`cache/dbd62c82-23a1-4bf8-a922-6390704f869c/imdb.db` under `SHOKO_HOME`;
ensure the directory is writable by Shoko. The IMDb source reports itself
unconfigured until the index exists. Check Shoko's log for update failures.

Search and link manually through Shoko's metadata UI. If an updated index is
missing episodes that Shoko already stored, the provider refuses to refresh
that series rather than deleting its episode links. Check the source files and
rebuild the index before retrying.
