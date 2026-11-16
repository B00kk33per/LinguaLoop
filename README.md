# LinguaLoop

English/Ukrainian vocabulary practice with generated translation exercises.

## Settings import and export

In **Settings**, **Export…** saves the values shown in the form as versioned JSON.
**Import…** loads an exported file into the form; review it and click **Save settings**.
Exports include the AI provider, model, Cloudflare account ID, reminder interval,
and vocabulary repository URL. API credentials and the local sync device identity
are never exported. Existing saved credentials are kept when importing.
Version 1 exports are also accepted; their obsolete Gist setting is replaced with
the default Git repository.

## Vocabulary sync with existing Git authentication

1. In **Settings → Vocabulary sync**, keep the prefilled repository
   `https://github.com/B00kk33per/LinguaLoop.git`, or enter another repository you
   can push to. HTTPS and `git@github.com:owner/repository.git` SSH remotes work.
2. Click **Sync vocabulary**. No API token or OAuth app registration is required
   in LinguaLoop. It uses the Git installation and authentication already set up
   on your computer. An existing local Git repository folder is also supported.
3. On other computers, use the same repository and their existing Git access.
   Sync before and after editing on another computer. Sync is manual.

The first sync automatically creates the **lingualoop-vocabulary** branch with
its own history. Each installation writes a JSON file named
`lingualoop-vocabulary-<device-id>.json` there. Vocabulary has the same visibility
as the repository: anyone who can read the repository can read the vocabulary.

LinguaLoop uses a separate bare Git cache under
`%LOCALAPPDATA%/LinguaLoop/vocabulary-git`. It never checks out, stages, commits, or
switches branches in your application source checkout, and it never pushes to
`main`. It supplies its own sync commit identity, so no additional user.name or
user.email configuration is needed.

Concurrent pushes are retried by fetching the latest branch, merging the JSON
state, and creating a normal descendant commit. LinguaLoop never force-pushes.
Unchanged vocabulary produces no redundant commit. Git or network failures keep
local vocabulary available for the next attempt. Git must be installed and have
working access to the selected repository; LinguaLoop does not install Git or
create credentials. Existing global/system Git credential helpers are used.

Matching ignores case and repeated whitespace in the prompt, within each language.
Words, translations, additions, edits, and deletion markers are synchronized.
Review scores, history, generated examples, synonyms, and AI metadata stay local.
Translation changes invalidate affected local AI metadata. Existing progress is
kept when a word is updated; deleting an item removes its local practice history.

Local edits are detected at sync time. For conflicting edits of the same entry,
the change detected by the latest sync wins; ties are deterministic, with deletion
winning. Keep device clocks accurate. A rename is an old-name deletion and a new
entry. Existing words on an upgraded installation form a baseline, so an old local
copy cannot undo a remote deletion. Do not remove device files or deletion markers
from the branch: they keep old copies from resurrecting deleted words.

Invalid vocabulary JSON aborts sync without importing or pushing it. Device files
are limited to 8 MB each, with up to 128 device files per collection.

## Regression checks

Run `dotnet run --project tests/LinguaLoop.Checks --configuration Debug`.
The checks use temporary SQLite databases and real temporary local Git repositories.
They cover concurrent pushes, deletions, conflicts, rejected pushes, settings
round-trips, and preservation of an application checkout with uncommitted changes.
They never connect to GitHub or access your real vocabulary or credentials.
