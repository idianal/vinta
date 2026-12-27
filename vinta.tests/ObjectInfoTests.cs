namespace Vinta.Tests;

public sealed class ObjectInfoTests
{
    // Trimmed from a real Account describe. Name lists itself as its compound field.
    internal const string Account = """
        {
          "name": "Account",
          "queryable": true,
          "fields": [
            { "name": "Id", "type": "id", "compoundFieldName": null },
            { "name": "Name", "type": "string", "compoundFieldName": "Name" },
            { "name": "BillingCity", "type": "string", "compoundFieldName": "BillingAddress" },
            { "name": "BillingAddress", "type": "address", "compoundFieldName": null },
            { "name": "Location__c", "type": "location", "compoundFieldName": null },
            { "name": "Logo__c", "type": "base64", "compoundFieldName": null },
            { "name": "AnnualRevenue", "type": "currency", "precision": 18, "scale": 2 }
          ]
        }
        """;

    [Fact]
    public void Read_ReadsNameQueryableAndFields()
    {
        var info = ObjectInfo.Read(Account);

        Assert.Equal("Account", info.Name);
        Assert.True(info.Queryable);
        Assert.Equal(7, info.Fields.Count);
        Assert.Equal(new FieldInfo("AnnualRevenue", "currency", 18, 2), info.Fields[6]);
    }

    [Fact]
    public void PullFields_LeavesOutCompoundAndBase64Fields()
    {
        var names = ObjectInfo.Read(Account).PullFields.Select(f => f.Name);

        Assert.Equal(["Id", "Name", "BillingCity", "AnnualRevenue"], names);
    }

    [Fact]
    public void PullQuery_SelectsThePullFields()
    {
        var soql = ObjectInfo.Read(Account).PullQuery(where: null);

        Assert.Equal("SELECT Id, Name, BillingCity, AnnualRevenue FROM Account", soql);
    }

    [Fact]
    public void PullQuery_AddsTheCondition()
    {
        var soql = ObjectInfo.Read(Account).PullQuery("Name LIKE 'A%'");

        Assert.EndsWith("FROM Account WHERE Name LIKE 'A%'", soql);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{ "queryable": true }""")]
    public void Read_RejectsUnreadableJson(string json)
    {
        Assert.Throws<VintaException>(() => ObjectInfo.Read(json));
    }
}
