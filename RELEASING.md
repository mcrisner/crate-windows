# Releasing Crate for Windows (from a Mac)

Nothing has to be built on your Mac. GitHub builds each tag on a Windows machine.

## Once

1. On github.com, create an empty **public** repository (no README).
2. In `~/Music/CrateWindows`, replace OWNER/REPO and run:

       git remote add origin https://github.com/OWNER/REPO.git
       git push -u origin main

3. Open the repository's **Actions** tab and wait for the first run to go green. It builds and tests but publishes nothing.

Everything in a public repository, including this code, can be read by anyone. The repository must stay public (and keep its name) for updates to reach people without a login.

## Every release

    git add -A
    git commit -m "What changed"
    git push
    git tag -a v0.1.1 -m "What changed"
    git push --tags

Pick a new, higher number each time. The release text on GitHub is always `release-notes.md` (a short install note, no changelog); the tag message is only for you. When the run goes green the release appears under **Releases** with `CrateForWindows-win-Setup.exe`. Send friends that file or the link to the release. Installed copies find the update on their next launch.

If the run fails, nothing is published. Fix it, commit, push, and tag the next number.

## Make an update required

Put the oldest version that may still download in `min-version.txt` (for example `0.3.0`), commit it, then release as usual. Older copies must update before downloading anything. `0.0.0` means no requirement. It can't be higher than the version being released.

Copies that are offline keep the last requirement they saw.

## Roll back

Installed copies only move to higher versions, so a rollback is the old code released under a new number. If v0.2.0 is bad and v0.1.0 was good:

    git restore --source v0.1.0 --staged --worktree .
    git commit -m "Roll back to 0.1.0"
    git push
    git tag -a v0.2.1 -m "Rolls back 0.2.0"
    git push --tags

Until that run finishes you can stop new installs of the bad version: on GitHub, open the v0.2.0 release, choose **Edit**, and tick **Set as a pre-release**. Crate ignores pre-releases. Don't delete old releases; delta updates are made from them.

To bring the newer work back later: `git revert` the rollback commit.
`git restore` also restores the old `min-version.txt`. Check it before tagging.

## Newer engines

Edit `tools/requirements.lock` (and `Engines.Pins` in `src/Crate.Core/Processes.cs`, which must match) or the links and hashes in `tools/fetch-engines.ps1`, then release.
