namespace Claims.Tests;

// MYT-3108: security regression + characterization tests for ClaimsRepository.Search.
// Expected behaviour comes from FINDING.md (product rules), not from the agent's tests.
public class MyTests
{
    private const int AnaMemberId = 1;

    private static ClaimsRepository Repo() => new(Db.CreateSeeded());

    private static long[] Ids(IEnumerable<Claim> claims) => claims.Select(c => c.Id).ToArray();

    // Test data is inserted with parameters too; only synthetic values.
    private static void Insert(Microsoft.Data.Sqlite.SqliteConnection db, params (long Id, int MemberId, string Description)[] rows)
    {
        foreach (var (id, memberId, description) in rows)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO claims VALUES (@id, @member, 'Test Clinic', @description, 10.0, 'paid', '2026-11-01')";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@member", memberId);
            cmd.Parameters.AddWithValue("@description", description);
            cmd.ExecuteNonQuery();
        }
    }

    // ---------- Sorting: allowlist only (security regression) ----------

    [Theory]
    [InlineData("amount, (SELECT name FROM members)")]                                     // subquery smuggled into ORDER BY
    [InlineData("amount;DROP TABLE claims")]                                               // stacked statement
    [InlineData("CASE WHEN (SELECT 1 FROM members WHERE id = 2) THEN amount ELSE id END")] // boolean-based blind probe
    [InlineData("submitted_at")]                                                           // raw column name is not a sort option
    [InlineData("id")]
    [InlineData("")]
    public void Search_SortByOutsideAllowlist_ThrowsArgumentException(string sortBy)
    {
        Assert.Throws<ArgumentException>(() => Repo().Search(AnaMemberId, "City Pharmacy", sortBy, "asc"));
    }

    [Theory]
    [InlineData("sideways")]
    [InlineData("asc; DROP TABLE claims")]
    [InlineData("")]
    public void Search_SortDirOutsideAllowlist_ThrowsArgumentException(string sortDir)
    {
        Assert.Throws<ArgumentException>(() => Repo().Search(AnaMemberId, "City Pharmacy", "amount", sortDir));
    }

    [Fact]
    public void Search_SortByStatusAscending_OrdersByStatus()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "City Pharmacy", "status", "asc"));

        Assert.Equal(new long[] { 105, 104 }, ids);
    }

    [Fact]
    public void Search_SortByDateDescending_OrdersBySubmittedDateNewestFirst()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "Bright Smiles Dental", "date", "desc"));

        Assert.Equal(new long[] { 103, 101 }, ids);
    }

    [Fact]
    public void Search_NegativePage_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Repo().Search(AnaMemberId, "dental", page: -1));
    }

    // ---------- Search: contains, any case, apostrophes, literal wildcards ----------

    [Fact]
    public void Search_PartialLowercaseText_FindsDescriptionsContainingIt()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "dental")).Order();

        Assert.Equal(new long[] { 101, 103 }, ids);
    }

    [Fact]
    public void Search_PartialProviderText_FindsClaimsOfThatProvider()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "pharmacy")).Order();

        Assert.Equal(new long[] { 104, 105 }, ids);
    }

    [Fact]
    public void Search_TextWithApostrophe_FindsProvider()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "O'Brien"));

        Assert.Equal(new long[] { 102 }, ids);
    }

    [Fact]
    public void Search_TextWithPercentSign_MatchesPercentLiterally()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "100%"));

        Assert.Equal(new long[] { 104 }, ids);
    }

    [Fact]
    public void Search_TextWithUnderscore_MatchesUnderscoreLiterally()
    {
        Assert.Empty(Repo().Search(AnaMemberId, "_"));
    }

    [Fact]
    public void Search_UppercaseText_FindsDescriptionsInAnyCase()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "DENTAL")).Order();

        Assert.Equal(new long[] { 101, 103 }, ids);
    }

    [Fact]
    public void Search_TextWithBrackets_MatchesBracketsLiterally()
    {
        // On SQL Server "[Lab]" unescaped is a character class and would also match "Lab work".
        var db = Db.CreateSeeded();
        Insert(db, (301, AnaMemberId, "[Lab] Blood test"), (302, AnaMemberId, "Lab work"));

        var ids = Ids(new ClaimsRepository(db).Search(AnaMemberId, "[Lab]"));

        Assert.Equal(new long[] { 301 }, ids);
    }

    [Fact]
    public void Search_TextWithBackslash_MatchesBackslashLiterally()
    {
        var db = Db.CreateSeeded();
        Insert(db, (301, AnaMemberId, @"Ref C:\scan"), (302, AnaMemberId, "Ref C:scan"));

        var ids = Ids(new ClaimsRepository(db).Search(AnaMemberId, @"C:\scan"));

        Assert.Equal(new long[] { 301 }, ids);
    }

    // ---------- Paging: 20 per page, own claims only ----------

    [Fact]
    public void Search_MoreThanOnePage_ReturnsTwentyThenRemainderOfOwnClaims()
    {
        var db = Db.CreateSeeded();
        Insert(db, Enumerable.Range(1, 25).Select(i => (1000L + i, AnaMemberId, $"Bulk visit {i}"))
                             .Append((2000L, 2, "Bulk visit other member")).ToArray());
        var repo = new ClaimsRepository(db);

        var first = repo.Search(AnaMemberId, "Bulk visit", "date", "asc", page: 0);
        var second = repo.Search(AnaMemberId, "Bulk visit", "date", "asc", page: 1);

        Assert.Equal(20, first.Count);
        Assert.Equal(5, second.Count);
        Assert.Equal(25, first.Concat(second).Select(c => c.Id).Distinct().Count(id => id < 2000));
    }

    // ---------- Tenant isolation (security regression) ----------

    [Theory]
    [InlineData("' OR 1=1 --")]
    [InlineData("%' OR member_id = 2 --")]
    [InlineData("crown")] // exists only for member 2
    public void Search_TextTargetingOtherMembers_ReturnsNoClaimsOfOtherMembers(string text)
    {
        Assert.DoesNotContain(Repo().Search(AnaMemberId, text), c => c.Id == 201);
    }

    [Fact]
    public void Search_EmptyText_ReturnsAllAndOnlyTheMembersClaims()
    {
        var ids = Ids(Repo().Search(AnaMemberId, "")).Order();

        Assert.Equal(new long[] { 101, 102, 103, 104, 105 }, ids);
    }
}
