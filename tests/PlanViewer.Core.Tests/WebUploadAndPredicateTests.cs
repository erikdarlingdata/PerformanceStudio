using System.Text;
using PlanViewer.Core.Models;
using PlanViewer.Web;

namespace PlanViewer.Core.Tests;

/// <summary>The web page's upload reader and its predicate test (#1005).</summary>
public class WebUploadAndPredicateTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnUploadedUtf16PlanWithoutAByteOrderMarkIsRead(bool bigEndian, bool oddLastByte)
    {
        const string xml = "<ShowPlanXML xmlns=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"></ShowPlanXML>";
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: false);
        byte[] bytes = [.. encoding.GetBytes(xml), .. oddLastByte ? new byte[] { 0x41 } : []];
        using var upload = new BrowserLikeStream(bytes);

        Assert.Equal(xml, await PlanViewFormat.ReadUploadAsync(upload));
    }

    [Fact]
    public void AGuessedSelectivityAloneIsAPredicateToShow()
    {
        Assert.True(PlanViewFormat.HasPredicates(new PlanNode { GuessedSelectivity = true }));
        Assert.False(PlanViewFormat.HasPredicates(new PlanNode()));
    }

    /// <summary>A browser's upload stream: no seeking, and only asynchronous reads.</summary>
    private sealed class BrowserLikeStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
