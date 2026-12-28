namespace Vinta.Tests;

public sealed class ValidationTests
{
    // Flags as Contact's describe gives them.
    private static readonly ObjectInfo Contact = new(
        "Contact",
        Queryable: true,
        Fields:
        [
            new("Id", "id", Nillable: false, DefaultedOnCreate: true),
            new("LastName", "string", Createable: true, Updateable: true, Nillable: false),
            new("FirstName", "string", Createable: true, Updateable: true),
            new("Name", "string", Nillable: false),
            new("OwnerId", "reference", Createable: true, Updateable: true, Nillable: false,
                DefaultedOnCreate: true),
            new("CreatedDate", "datetime", Nillable: false, DefaultedOnCreate: true),
            new("Legacy_Id__c", "string", Createable: true),
        ],
        Createable: true,
        Updateable: true,
        Deletable: true);

    [Theory]
    [InlineData("insert", new[] { "LastName", "FirstName" })]
    [InlineData("insert", new[] { "lastname", "_source_id", "_note" })]
    [InlineData("update", new[] { "Id", "FirstName" })]
    [InlineData("delete", new[] { "Id", "CreatedDate", "Nme" })]
    public void Check_AcceptsAValidTable(string operation, string[] columns)
    {
        Assert.Empty(Validation.Check(Contact, columns, operation));
    }

    [Fact]
    public void Check_ReportsEveryProblemOfAnInsert()
    {
        var problems = Validation.Check(
            Contact, ["Id", "Nme", "CreatedDate", "FirstName"], "insert");

        Assert.Equal(
            [
                "Id cannot be set on insert; rename it to _source_id to keep it",
                "Nme is not a field of Contact",
                "CreatedDate cannot be written on insert",
                "LastName is required on insert",
            ],
            problems);
    }

    [Fact]
    public void Check_ReportsAFieldThatCanOnlyBeSetOnInsert()
    {
        var problems = Validation.Check(Contact, ["Id", "Legacy_Id__c"], "update");

        Assert.Equal(["Legacy_Id__c cannot be written on update"], problems);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public void Check_NeedsAnId(string operation)
    {
        var problems = Validation.Check(Contact, ["FirstName", "_id"], operation);

        Assert.Contains($"an Id column is needed to {operation} records", problems);
    }

    [Theory]
    [InlineData("insert", "inserted")]
    [InlineData("update", "updated")]
    [InlineData("delete", "deleted")]
    public void Check_ReportsAnObjectThatDoesNotAllowTheOperation(string operation, string done)
    {
        var history = new ObjectInfo("AccountHistory", true, [new("Id", "id")]);

        var problems = Validation.Check(history, ["Id"], operation);

        Assert.Equal($"AccountHistory records cannot be {done}", problems[0]);
    }

    [Theory]
    [InlineData("load.contact_insert", "insert")]
    [InlineData("load.Contact_INSERT", "insert")]
    [InlineData("load.contact", "delete")]
    [InlineData("load.contact_inserted", "delete")]
    public void CheckName_AcceptsAMatchingOrNeutralName(string table, string operation)
    {
        Assert.Null(Validation.CheckName(table, operation));
    }

    [Fact]
    public void CheckName_RefusesANameForAnotherOperation()
    {
        Assert.Equal(
            "load.contact_update is named for update, but --op is delete.",
            Validation.CheckName("load.contact_update", "delete"));
    }
}
