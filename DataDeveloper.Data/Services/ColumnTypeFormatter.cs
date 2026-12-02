using DataDeveloper.Data.Models;

namespace DataDeveloper.Data.Services;

/// <summary>
/// Formats a column's data type for display, with its length or precision where the type has one.
/// </summary>
public static class ColumnTypeFormatter
{
    /// <summary>
    /// The data type followed by its size, such as <c>varchar (50)</c>, <c>nvarchar (max)</c> or
    /// <c>decimal(10, 2)</c>. Integer, bit and date/time types carry no size.
    /// </summary>
    public static string Format(ColumnModel column)
    {
        var text = column.DataType;

        switch (column.DataType.ToLower())
        {
            case "varchar":
            case "nvarchar":
            case "char":
                text += $" ({(column.Length == -1 ? "max" : column.Length)})";
                break;

            case "int":
            case "bigint":
            case "numeric":
            case "real":
            case "smallint":
            case "tinyint":
            case "bit":
                break;

            default:
                if (column.DataType.Contains("date") || column.DataType.Contains("time"))
                    break;

                if (column.Precision != 0)
                    text += $"({column.Precision}{(column.Scale != 0 ? $", {column.Scale}" : "")})";
                break;
        }

        return text;
    }
}
