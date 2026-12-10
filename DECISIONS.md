# Decisions

Keep this short and honest. Bullet points are fine. We read this before we read your code.

## Where the spec was unclear, contradictory, or silent

- **§3.2 (dedup attachments by hash) vs §3.5 (families intact). This contradiction caused INGEST-4471.**
  The old tool suppressed each attachment on its own by sha256. `vendor-report.pdf` on the FW email (DOC-000005) was dropped because the same PDF was on DOC-000001. mlee's copy of the budget email (DOC-000009) lost both its attachments.
  *Decided:* §3.5 wins. Dedup happens on whole **families** only, and attachments are never suppressed on their own. §3.2 is read as "an attachment's identity is its sha256". That identity is used when comparing families.
  *Considered:* keeping attachment-level dedup and adding a "parent kept" check. Rejected, because a kept email would still arrive without its attachments.

- **When are two families duplicates?** The spec doesn't say.
  *Decided:* they must have the same top-level identity (sha256 for loose files, the §3.3 email key for emails) **and** the same set of attachment hashes. If two copies of "the same" email have different attachments, both are kept. This way, suppressing a family can never lose content that the surviving copy doesn't have. It errs towards a reviewer seeing a near-duplicate rather than missing an attachment.

- **§3.4 (dedup across the whole batch) vs §4 (each custodian's set complete and self-contained). This is a direct conflict, and it's the one I'd most like to ask you about.**
  Under batch-wide dedup, mlee's `policy.docx` (DOC-000013) and mlee's copy of the budget email are suppressed. If jsmith is later severed, mlee's set no longer contains them. Batch-wide dedup normally satisfies §4 with an "All Custodians" field, but §5 fixes the columns, so that field can't be added.
  *Decided:* dedup stays **batch-wide**. The ticket and the team explicitly ask for *cross-mailbox* dedup, which means nothing if dedup is per custodian, and batch-wide is today's behaviour. If the answer turns out to be per-custodian, the change is small: put the custodian at the front of the family key in `Deduper.BuildFamilyKey`. I deliberately didn't build both modes (see "Working with the AI").
  *Recommendation:* agree an `AllCustodians` column (or a sidecar file) with the ingest team. That is the only way to meet both §3.4 and §4. Until then, §4 is **not** met for suppressed copies, and the team lead or legal needs to know.

- **§3.3: what counts as "the same email"?** The spec says why copies differ but gives no rule.
  *Decided:* a SHA-256 over the normalised `from` (trimmed, lower-case), `to` (lower-cased, sorted), `subject` (trimmed, *no* RE:/FW: stripping), `sentDate` (converted to UTC) and `body` (CRLF to LF, trailing whitespace removed). This matches DOC-000001 and DOC-000009 in the sample, which differ in sender case, UTC offset and line endings.
  *Not included:* there are no CC, BCC or Message-ID fields in the schema. A Message-ID would be a much better key. BCC differences between Sent Items and Inbox would be a known blind spot.

- **§6.1 order independence vs "the first one we see is kept".** The old survivor depended on input order.
  *Decided:* the survivor is the family whose top-level DocId sorts first (ordinal). Rows are written sorted by DocId, so the output is byte-identical for any input order (there's a test for this).
  *Considered:* preferring the sender's copy (Sent Items). That isn't determinable from the schema.

- **§5 "Attachments carry their family's top-level email date" / FamilyID.** The old code used the *immediate* parent, which is wrong for nested attachments: their parent is an attachment with no date. Both now come from the top-level document. If the top-level document isn't an email (for example a loose zip with children), SentDate is empty.

- **SentDate parsing.** The spec says the value always has an offset. If it doesn't, I assume UTC, not the machine's local time zone, so results don't change between machines. Fractional seconds are truncated, not rounded. An email whose date can't be parsed **stops the run** with an error naming the docId, rather than writing a wrong date. On a 2M-document batch that may be too harsh, so I'd like a decision on this.

- **CSV quoting.** The spec is silent. File names containing commas would shift columns. Values are now quoted the RFC 4180 way *only when needed*, so normal rows are byte-identical to before. I'd confirm this with the ingest team, because "the ingest job breaks if they change".

- **Same hash, different docType** (for example an email whose bytes match a loose file). These are not treated as duplicates, because §3.1 and §3.2 only compare within a type.

- **Bad input** (duplicate docId, missing parent, parentId cycle). The spec says it can't happen. The tool now stops with exit code 1 and a clear message instead of a `KeyNotFoundException` or silently overwriting.

## What I changed and why

- `Deduper.cs`: rewritten to dedup whole families (see above). This fixes INGEST-4471, adds §3.3 email dedup, picks survivors deterministically (§6.1), takes FamilyID and SentDate from the top-level document, formats SentDate as UTC, and validates parent links.
- `LoadFileWriter.cs`: quotes values only when needed. The header is unchanged.
- `Program.cs`: reads the batch as a stream instead of loading the whole file as one string first. Bad input exits with code 1 and a message instead of a stack trace. The summary line is unchanged (in = out + suppressed, where suppressed counts every document, attachments included).
- Tests went from 3 to 25. They cover: a regression test on `data/batch-sample.json` for the ticket, nested families, cross-mailbox matches and non-matches (one per field), different attachment sets, order independence, bad input (missing parent, parentId cycle), the date format and CSV quoting.
- Sample result: 16 documents in, 12 out, 4 suppressed (DOC-000009/10/11 and DOC-000013).

## What I didn't get to

- **§6.2 scale (2M documents) hasn't been tested.** Everything stays in memory, email bodies included. That's probably a few GB at the top end. There's no benchmark yet.
- §4 is not met while dedup is batch-wide (see above). This needs a product or legal decision.
- No end-to-end test that runs the actual executable and checks the exit code and summary line.
- The email key hasn't been tested on real-world variation (display names like `"John Smith" <john@x>`, quoted-printable leftovers, HTML-only bodies, time-zone abbreviations).
- `docType` values are compared exactly and case-sensitively. Unknown types are treated like loose files.

## What I'd do next

1. Get the §3.4 vs §4 call made, and agree an `AllCustodians`/`DupCustodians` column (or a sidecar file) with the ingest team.
2. Ask for Message-ID / CC in the batch schema and prefer Message-ID as the email key when it's present.
3. Scale: compute each email's key while reading the JSON and drop the body. Hold only small per-document records. Then benchmark on a synthetic 2M-document batch.
4. Write a duplicates report (which document was suppressed in favour of which), so suppression can be audited and defended.
5. An end-to-end test that compares the CLI output byte-for-byte with a golden file.

## If you reimplemented in another language

- Not applicable. I stayed in C# / .NET 8. The CLI contract and the load-file header are unchanged.

## Working with the AI

- I used Claude Code (Opus) for the whole exercise. The transcript is in the repo root: `AI Transcript.txt`.
- **What it got right:** it found the root cause from the sample data (attachment-level hash dedup splitting families). It also spotted the §3.4 vs §4 conflict, the missing UTC conversion and the immediate-parent bug for nested attachments. Before accepting the fix, I checked the sample output: DOC-000005 is back, and only DOC-000009/10/11 and DOC-000013 are suppressed.
- **What I pushed back on:**
  - **Naming.** Its first version used names like `byId`, `topOf`, `d`, `cur`, `sb`, `dto`, and test helpers called `B`, `Ids` and `Att`. I had it rename everything to say what it holds (`documentsById`, `familyMembersByTopLevelId`, `survivingTopLevelIdByFamilyKey`, `BuildBatch`, `KeptDocIds`, ...). This is code a teammate has to pick up, and the dedup logic is hard enough to follow without guessing what `cur` is. I checked the renames by confirming that the load file was byte-identical before and after.
  - **Removed the `DedupScope` switch** (`Global` / `PerCustodian` enum, an extra `Run` overload and its test). It built both sides of the §3.4 vs §4 question. That question isn't resolved, so code for the losing side is speculative: nobody asked for it, it isn't reachable from the CLI, and it would have to be maintained anyway. The right output for an open question is a clear decision in this document plus a question to the team, not a feature flag. The per-custodian change is a one-line change to the family key if it's ever needed.
  - **Simplified the parent-chain walk.** It cached the top-level document for every document and tracked visited ids in a HashSet. Parent chains are one to three levels deep (email, then attachment, then attachment of attachment), so caching saves nothing worth having. I replaced it with a plain loop and a hop limit, which still protects against a malformed batch looping forever. A test now covers the cycle case.
  - **What I kept, even though it looked extra:** quoting CSV only when needed (a comma in a file name otherwise corrupts the row, which is a real ingest bug, not polish); reading the JSON as a stream (three lines, and relevant at the §6.2 scale); and clear errors for missing parents or duplicate docIds instead of a `KeyNotFoundException`.
- **Warning for a teammate:** the AI will quietly pick a side in a spec conflict, or build both sides "to be safe". Both hide a decision that a person should own. Read its diff looking for code nobody asked for, not just for bugs.
