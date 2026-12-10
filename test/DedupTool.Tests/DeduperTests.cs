using System.Text.Json;
using DedupTool;
using Xunit;

namespace DedupTool.Tests;

public class DeduperTests
{
    // ---------- builders ----------

    private static Document LooseFile(string docId, string custodian, string sha256) => new()
    {
        DocId = docId, Custodian = custodian, DocType = "loose", FileName = docId + ".txt", Sha256 = sha256, SizeBytes = 10,
    };

    /// <summary>Named arguments match Document fields; <paramref name="to"/> defaults to a single recipient.</summary>
    private static Document EmailMessage(string docId, string custodian, string sha256,
        string sent = "2024-03-05T14:22:00-05:00", string from = "a@example.com",
        string subject = "Subject", string body = "Body", params string[] to) => new()
    {
        DocId = docId, Custodian = custodian, DocType = "email", FileName = docId + ".eml", Sha256 = sha256, SizeBytes = 100,
        SentDate = sent, From = from, To = to.Length == 0 ? new List<string> { "b@example.com" } : to.ToList(),
        Subject = subject, Body = body,
    };

    private static Document Attachment(string docId, string parentDocId, string custodian, string sha256) => new()
    {
        DocId = docId, ParentId = parentDocId, Custodian = custodian, DocType = "attachment", FileName = docId + ".pdf",
        Sha256 = sha256, SizeBytes = 50,
    };

    private static Batch BuildBatch(params Document[] documents) => new() { BatchId = "test-batch", Documents = documents.ToList() };

    private static HashSet<string> KeptDocIds(DedupResult dedupResult) => dedupResult.Rows.Select(row => row.DocId).ToHashSet();

    private static Batch LoadSample()
    {
        var sampleBatchPath = Path.Combine(AppContext.BaseDirectory, "batch-sample.json");
        return JsonSerializer.Deserialize<Batch>(File.ReadAllText(sampleBatchPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    // ---------- existing behaviour ----------

    [Fact]
    public void IdenticalLooseDocuments_SecondIsSuppressed()
    {
        var dedupResult = Deduper.Run(BuildBatch(LooseFile("A", "c1", "h1"), LooseFile("B", "c2", "h1")));

        Assert.Single(dedupResult.Rows);
        Assert.Equal("A", dedupResult.Rows[0].DocId);
        Assert.Equal(1, dedupResult.Suppressed);
    }

    [Fact]
    public void DistinctDocuments_AllKept()
    {
        var dedupResult = Deduper.Run(BuildBatch(LooseFile("A", "c1", "h1"), LooseFile("B", "c1", "h2")));

        Assert.Equal(2, dedupResult.Rows.Count);
        Assert.Equal(0, dedupResult.Suppressed);
    }

    [Fact]
    public void LoadFile_StartsWithFixedHeader()
    {
        var csvOutput = LoadFileWriter.ToCsv(Array.Empty<LoadFileRow>());

        Assert.StartsWith("DocID,FamilyID,ParentID,Custodian,DocType,FileName,SentDate,Hash\n", csvOutput);
    }

    // ---------- INGEST-4471: families stay intact ----------

    [Fact]
    public void AttachmentSharedAcrossDifferentEmails_IsKeptOnBoth()
    {
        // Same PDF attached to two unrelated emails: neither email may lose it.
        var dedupResult = Deduper.Run(BuildBatch(
            EmailMessage("E1", "c1", "e1", subject: "One"), Attachment("A1", "E1", "c1", "pdf"),
            EmailMessage("E2", "c1", "secondEmail", subject: "Two"), Attachment("A2", "E2", "c1", "pdf")));

        Assert.Equal(new HashSet<string> { "E1", "A1", "E2", "A2" }, KeptDocIds(dedupResult));
        Assert.Equal(0, dedupResult.Suppressed);
    }

    [Fact]
    public void Sample_Ingest4471_EveryKeptEmailHasAllItsAttachments()
    {
        var batch = LoadSample();
        var dedupResult = Deduper.Run(batch);
        var keptDocIds = KeptDocIds(dedupResult);

        var keptTopLevelDocuments = batch.Documents
            .Where(document => document.ParentId == null && keptDocIds.Contains(document.DocId));
        foreach (var keptTopLevelDocument in keptTopLevelDocuments)
        {
            var expectedAttachmentIds = batch.Documents
                .Where(document => document.ParentId == keptTopLevelDocument.DocId)
                .Select(attachment => attachment.DocId);
            Assert.All(expectedAttachmentIds, docId => Assert.Contains(docId, keptDocIds));
        }
        // The specific document from the ticket: the vendor report on the FW email.
        Assert.Contains("DOC-000005", keptDocIds);
    }

    [Fact]
    public void Sample_ExpectedOutput()
    {
        var dedupResult = Deduper.Run(LoadSample());

        // mlee's copy of the budget email family (9,10,11) duplicates jsmith's (1,2,3);
        // mlee's policy.docx (13) duplicates jsmith's (8).
        Assert.Equal(new HashSet<string> { "DOC-000009", "DOC-000010", "DOC-000011", "DOC-000013" },
            LoadSample().Documents.Select(document => document.DocId).Except(KeptDocIds(dedupResult)).ToHashSet());
        Assert.Equal(4, dedupResult.Suppressed);
        Assert.Equal(12, dedupResult.Rows.Count);
    }

    [Fact]
    public void NestedAttachment_FamilyIdAndDateComeFromTopLevelEmail()
    {
        var dedupResult = Deduper.Run(BuildBatch(
            EmailMessage("E1", "c1", "e1", sent: "2024-03-05T14:22:00-05:00"),
            Attachment("A1", "E1", "c1", "inner-eml"),
            Attachment("A2", "A1", "c1", "pdf")));

        var nestedAttachmentRow = dedupResult.Rows.Single(row => row.DocId == "A2");
        Assert.Equal("E1", nestedAttachmentRow.FamilyId);
        Assert.Equal("A1", nestedAttachmentRow.ParentId);
        Assert.Equal("2024-03-05T19:22:00Z", nestedAttachmentRow.SentDate);
    }

    [Fact]
    public void DuplicateFamily_IsSuppressedWholeIncludingNestedAttachments()
    {
        var dedupResult = Deduper.Run(BuildBatch(
            EmailMessage("E1", "c1", "x1"), Attachment("A1", "E1", "c1", "inner"), Attachment("A2", "A1", "c1", "pdf"),
            EmailMessage("E2", "c2", "x2"), Attachment("B1", "E2", "c2", "inner"), Attachment("B2", "B1", "c2", "pdf")));

        Assert.Equal(new HashSet<string> { "E1", "A1", "A2" }, KeptDocIds(dedupResult));
        Assert.Equal(3, dedupResult.Suppressed);
    }

    // ---------- §3.3 cross-mailbox email dedup ----------

    [Fact]
    public void SameEmailFromTwoMailboxes_DifferentBytes_IsDeduplicated()
    {
        var dedupResult = Deduper.Run(BuildBatch(
            EmailMessage("E1", "sender", "hashA", sent: "2024-03-05T14:22:00-05:00", from: "John@Example.com",
                body: "Hi\nThanks", to: "maria@example.com"),
            EmailMessage("E2", "recipient", "hashB", sent: "2024-03-05T19:22:00Z", from: "john@example.com",
                body: "Hi\r\nThanks\r\n", to: "MARIA@example.com")));

        Assert.Equal(new HashSet<string> { "E1" }, KeptDocIds(dedupResult));
        Assert.Equal(1, dedupResult.Suppressed);
    }

    [Theory]
    [InlineData("subject")]
    [InlineData("body")]
    [InlineData("sent")]
    [InlineData("from")]
    [InlineData("to")]
    public void EmailsDifferingInContent_AreNotDeduplicated(string differingField)
    {
        var secondEmail = EmailMessage("E2", "c2", "h2",
            subject: differingField == "subject" ? "Other" : "Subject",
            body: differingField == "body" ? "Other" : "Body",
            sent: differingField == "sent" ? "2024-03-05T14:23:00-05:00" : "2024-03-05T14:22:00-05:00",
            from: differingField == "from" ? "z@example.com" : "a@example.com",
            to: differingField == "to" ? "z@example.com" : "b@example.com");

        var dedupResult = Deduper.Run(BuildBatch(EmailMessage("E1", "c1", "h1"), secondEmail));

        Assert.Equal(2, dedupResult.Rows.Count);
    }

    [Fact]
    public void SameEmailButDifferentAttachments_BothKept()
    {
        // Never suppress a family whose attachments the survivor does not have.
        var dedupResult = Deduper.Run(BuildBatch(
            EmailMessage("E1", "c1", "h1"), Attachment("A1", "E1", "c1", "pdf"),
            EmailMessage("E2", "c2", "h2"), Attachment("B1", "E2", "c2", "pdf"), Attachment("B2", "E2", "c2", "xlsx")));

        Assert.Equal(5, dedupResult.Rows.Count);
    }

    [Fact]
    public void EmailMatchingLooseFileHash_NotDeduplicatedAcrossTypes()
    {
        var dedupResult = Deduper.Run(BuildBatch(EmailMessage("E1", "c1", "same"), LooseFile("L1", "c1", "same")));

        Assert.Equal(2, dedupResult.Rows.Count);
    }

    // ---------- §6.1 order independence ----------

    [Fact]
    public void OutputIsIndependentOfInputOrder()
    {
        var batch = LoadSample();
        var csvFromOriginalOrder = LoadFileWriter.ToCsv(Deduper.Run(batch).Rows);

        var reversedBatch = new Batch { BatchId = batch.BatchId, Documents = Enumerable.Reverse(batch.Documents).ToList() };
        var csvFromReversedOrder = LoadFileWriter.ToCsv(Deduper.Run(reversedBatch).Rows);

        Assert.Equal(csvFromOriginalOrder, csvFromReversedOrder);
    }

    // ---------- §5 load file format ----------

    [Theory]
    [InlineData("2024-03-05T14:22:00-05:00", "2024-03-05T19:22:00Z")]
    [InlineData("2024-03-05T19:22:00Z", "2024-03-05T19:22:00Z")]
    [InlineData("2024-03-05T19:22:00.987+00:00", "2024-03-05T19:22:00Z")]
    [InlineData("2024-03-06T01:30:00+05:30", "2024-03-05T20:00:00Z")]
    public void SentDate_IsUtcWithoutFractionOrOffset(string rawSentDate, string expectedUtc)
    {
        Assert.Equal(expectedUtc, Deduper.FormatSentDateUtc(rawSentDate, "X"));
    }

    [Fact]
    public void LooseFile_HasEmptySentDateAndOwnFamilyId()
    {
        var looseFileRow = Deduper.Run(BuildBatch(LooseFile("L1", "c1", "h"))).Rows.Single();

        Assert.Equal("", looseFileRow.SentDate);
        Assert.Equal("L1", looseFileRow.FamilyId);
        Assert.Equal("", looseFileRow.ParentId);
    }

    [Fact]
    public void Csv_QuotesValuesContainingCommasOrQuotes()
    {
        var csvOutput = LoadFileWriter.ToCsv(new[]
        {
            new LoadFileRow { DocId = "D1", FamilyId = "D1", FileName = "Budget, \"final\".xlsx", Hash = "h" },
        });

        Assert.Contains("D1,D1,,,,\"Budget, \"\"final\"\".xlsx\",,h\n", csvOutput);
    }

    [Fact]
    public void ParentIdCycle_FailsInsteadOfLoopingForever()
    {
        Assert.Throws<InvalidDataException>(() => Deduper.Run(BuildBatch(
            Attachment("A1", "A2", "c1", "h1"), Attachment("A2", "A1", "c1", "h2"))));
    }

    [Fact]
    public void MissingParent_FailsWithClearError()
    {
        var thrownError = Assert.Throws<InvalidDataException>(() => Deduper.Run(BuildBatch(Attachment("A1", "MISSING-PARENT", "c1", "h"))));
        Assert.Contains("MISSING-PARENT", thrownError.Message);
    }
}
