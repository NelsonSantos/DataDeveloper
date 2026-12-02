using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class ColumnTypeFormatterTests
{
    [Theory]
    [InlineData("varchar", 50, 0, 0, "varchar (50)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar (max)")]
    [InlineData("int", 4, 10, 0, "int")]
    [InlineData("decimal", 0, 10, 2, "decimal(10, 2)")]
    [InlineData("decimal", 0, 10, 0, "decimal(10)")]
    [InlineData("datetime2", 0, 7, 0, "datetime2")]
    [InlineData("text", 0, 0, 0, "text")]
    public void Format_AddsSizeWhereTheTypeHasOne(string type, int length, int precision, int scale, string expected)
    {
        var column = new ColumnModel { DataType = type, Length = length, Precision = precision, Scale = scale };

        Assert.Equal(expected, ColumnTypeFormatter.Format(column));
    }
}
