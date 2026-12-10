using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DedupTool;

/// <summary>
/// Family-level deduplication.
///
/// The unit of deduplication is the <b>family</b> (a top-level document plus every
/// descendant attachment), never an individual attachment. A family is suppressed
/// only when another family has the same top-level identity AND the same set of
/// attachments, so suppressing a family can never lose content the survivor lacks
/// (SPEC §3.5; this was the cause of INGEST-4471).
///
/// Top-level identity:
///   - loose file: sha256 (SPEC §3.1)
///   - email: a normalised content key (SPEC §3.3), because copies of the same
///     message from different mailboxes have different raw bytes.
///
/// The survivor of a duplicate group is the family whose top-level DocId sorts
/// first (ordinal), so output does not depend on input order (SPEC §6.1).
///
/// Dedup runs across the whole batch (SPEC §3.4). This conflicts with SPEC §4
/// (self-contained custodian sets); see DECISIONS.md.
/// </summary>
public static class Deduper
{
    private const char FieldSeparator = '\u001f';

    public static DedupResult Run(Batch batch)
    {
        var documentsById = new Dictionary<string, Document>(batch.Documents.Count, StringComparer.Ordinal);
        foreach (var document in batch.Documents)
        {
            if (!documentsById.TryAdd(document.DocId, document))
                throw new InvalidDataException($"Duplicate docId '{document.DocId}' in batch.");
        }

        // Group every document under the DocId of its top-level ancestor.
        var familyMembersByTopLevelId = new Dictionary<string, List<Document>>(StringComparer.Ordinal);
        foreach (var document in batch.Documents)
        {
            var topLevelDocument = ResolveTopLevelDocument(document, documentsById);
            if (!familyMembersByTopLevelId.TryGetValue(topLevelDocument.DocId, out var familyMembers))
                familyMembersByTopLevelId[topLevelDocument.DocId] = familyMembers = new List<Document>();
            familyMembers.Add(document);
        }

        // For each distinct family key, keep the family whose top-level DocId sorts first.
        var survivingTopLevelIdByFamilyKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (topLevelId, familyMembers) in familyMembersByTopLevelId)
        {
            var familyKey = BuildFamilyKey(documentsById[topLevelId], familyMembers);
            if (!survivingTopLevelIdByFamilyKey.TryGetValue(familyKey, out var currentSurvivorId)
                || string.CompareOrdinal(topLevelId, currentSurvivorId) < 0)
            {
                survivingTopLevelIdByFamilyKey[familyKey] = topLevelId;
            }
        }
        var survivingTopLevelIds = new HashSet<string>(survivingTopLevelIdByFamilyKey.Values, StringComparer.Ordinal);

        var loadFileRows = new List<LoadFileRow>();
        var suppressedDocumentCount = 0;
        foreach (var (topLevelId, familyMembers) in familyMembersByTopLevelId)
        {
            if (!survivingTopLevelIds.Contains(topLevelId))
            {
                suppressedDocumentCount += familyMembers.Count;
                continue;
            }

            var topLevelDocument = documentsById[topLevelId];
            var familySentDateUtc = topLevelDocument.DocType == "email"
                ? FormatSentDateUtc(topLevelDocument.SentDate, topLevelDocument.DocId)
                : "";

            foreach (var member in familyMembers)
            {
                loadFileRows.Add(new LoadFileRow
                {
                    DocId = member.DocId,
                    FamilyId = topLevelId,
                    ParentId = member.ParentId ?? "",
                    Custodian = member.Custodian,
                    DocType = member.DocType,
                    FileName = member.FileName,
                    SentDate = familySentDateUtc,
                    Hash = member.Sha256,
                });
            }
        }

        // Row order is not significant (SPEC §5), but a stable order makes output byte-identical.
        loadFileRows.Sort((left, right) => string.CompareOrdinal(left.DocId, right.DocId));
        return new DedupResult(loadFileRows, suppressedDocumentCount);
    }

    /// <summary>
    /// Walks the parentId chain up to the document with no parent. Chains are only
    /// a few levels deep, so no caching. The hop limit stops a malformed batch with a
    /// parentId cycle from looping forever.
    /// </summary>
    private static Document ResolveTopLevelDocument(Document startDocument, Dictionary<string, Document> documentsById)
    {
        var currentDocument = startDocument;
        for (var hops = 0; currentDocument.ParentId != null; hops++)
        {
            if (hops > documentsById.Count)
                throw new InvalidDataException($"parentId cycle detected at '{startDocument.DocId}'.");
            if (!documentsById.TryGetValue(currentDocument.ParentId, out var parentDocument))
                throw new InvalidDataException(
                    $"Document '{currentDocument.DocId}' references missing parent '{currentDocument.ParentId}'.");
            currentDocument = parentDocument;
        }
        return currentDocument;
    }

    /// <summary>
    /// Key identifying a family's content. Includes the top-level identity and the
    /// multiset of attachment hashes, so two families only collide if suppressing
    /// one loses nothing.
    /// </summary>
    internal static string BuildFamilyKey(Document topLevelDocument, List<Document> familyMembers)
    {
        var topLevelIdentity = topLevelDocument.DocType == "email"
            ? "email:" + BuildEmailIdentityKey(topLevelDocument)
            : topLevelDocument.DocType + ":" + topLevelDocument.Sha256;

        var sortedAttachmentHashes = familyMembers
            .Where(member => !ReferenceEquals(member, topLevelDocument))
            .Select(attachment => attachment.Sha256)
            .OrderBy(attachmentHash => attachmentHash, StringComparer.Ordinal);

        var familyKeyBuilder = new StringBuilder(topLevelIdentity);
        foreach (var attachmentHash in sortedAttachmentHashes)
            familyKeyBuilder.Append('|').Append(attachmentHash);

        return familyKeyBuilder.ToString();
    }

    /// <summary>
    /// Normalised identity of an email for cross-mailbox dedup (SPEC §3.3).
    /// Normalises the things the spec says vary between mailboxes (encoding, line
    /// endings) plus address case and the sent-date offset.
    /// </summary>
    internal static string BuildEmailIdentityKey(Document email)
    {
        var sortedRecipients = (email.To ?? new List<string>())
            .Select(NormaliseAddress)
            .OrderBy(recipient => recipient, StringComparer.Ordinal);

        var normalisedFields = new[]
        {
            NormaliseAddress(email.From),
            string.Join(";", sortedRecipients),
            (email.Subject ?? "").Trim(),
            NormaliseDateForKey(email.SentDate),
            NormaliseBody(email.Body),
        };
        var canonicalEmailText = string.Join(FieldSeparator, normalisedFields);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalEmailText)));
    }

    private static string NormaliseAddress(string? emailAddress) => (emailAddress ?? "").Trim().ToLowerInvariant();

    private static string NormaliseBody(string? body)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var bodyLines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Join("\n", bodyLines.Select(line => line.TrimEnd())).Trim();
    }

    /// <summary>Falls back to the trimmed raw text so an unparseable date still compares consistently.</summary>
    private static string NormaliseDateForKey(string? rawSentDate) =>
        TryParseSentDate(rawSentDate, out var parsedSentDate) ? FormatAsUtc(parsedSentDate) : (rawSentDate ?? "").Trim();

    private static bool TryParseSentDate(string? rawSentDate, out DateTimeOffset parsedSentDate) =>
        DateTimeOffset.TryParse(rawSentDate, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out parsedSentDate);

    private static string FormatAsUtc(DateTimeOffset sentDate) =>
        sentDate.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>SPEC §5: UTC, exactly yyyy-MM-ddTHH:mm:ssZ, fractional seconds truncated.</summary>
    internal static string FormatSentDateUtc(string? rawSentDate, string emailDocId)
    {
        if (string.IsNullOrWhiteSpace(rawSentDate)) return "";
        if (!TryParseSentDate(rawSentDate, out var parsedSentDate))
            throw new InvalidDataException($"Email '{emailDocId}' has unparseable sentDate '{rawSentDate}'.");
        return FormatAsUtc(parsedSentDate);
    }
}
