using System;
using DotNetApiGateway.Formatters;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Tests for the XmlFormatter class.
/// </summary>
public class XmlFormatterTests
{
    /// <summary>
    /// Verifies that serializing a null object results in an XML string representing a null element.
    /// </summary>
    [Fact]
    public void Serialize_NullObject_ReturnsNullElement()
    {
        var xml = XmlFormatter.Serialize<object>(null!);
        Assert.Equal("<null />", xml.Trim());
    }

    /// <summary>
    /// Verifies that serializing a simple object produces XML containing the expected element and property values.
    /// </summary>
    [Fact]
    public void Serialize_SimpleObject_ReturnsValidXml()
    {
        var obj = new TestClass { Id = 1, Name = "Test" };
        var xml = XmlFormatter.Serialize(obj);
        Assert.Contains("<TestClass", xml);
        Assert.Contains("<Id>1</Id>", xml);
        Assert.Contains("<Name>Test</Name>", xml);
    }

    /// <summary>
    /// Verifies that serializing an exception produces XML with an error element and the exception message is properly escaped.
    /// </summary>
    [Fact]
    public void Serialize_Exception_ReturnsErrorXmlWithEscapedMessage()
    {
        var xml = XmlFormatter.Serialize(new ThrowingClass());
        Assert.Contains("<error>", xml);
        Assert.Contains("<message>", xml);
        var start = xml.IndexOf("<message>", StringComparison.Ordinal) + "<message>".Length;
        var message = xml.Substring(start, xml.IndexOf("</message>", start, StringComparison.Ordinal) - start);
        Assert.DoesNotContain("<", message);
    }

    /// <summary>
    /// Verifies that escaping and then unescaping a string with special characters preserves the original string.
    /// </summary>
    [Fact]
    public void EscapeAndUnescape_RoundTripPreservesOriginal()
    {
        var original = "Special chars: & < > \" '";
        var escaped = XmlFormatter.EscapeXml(original);
        var unescaped = XmlFormatter.UnescapeXml(escaped);
        Assert.Equal(original, unescaped);
    }

    public class TestClass
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    public class ThrowingClass
    {
        public string Value
        {
            get => throw new InvalidOperationException("Invalid <data> & \"test\"");
            set { }
        }
    }
}