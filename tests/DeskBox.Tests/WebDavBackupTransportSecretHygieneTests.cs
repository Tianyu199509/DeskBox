using System.Net;
using System.Text;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// The WebDAV transport holds the provider secret as a plain positional field.
/// Nothing may turn it into text: the transport options must not print it, and
/// every failure the cloud-backup orchestrator writes to the log (HTTP errors,
/// the transfer timeout, refused redirects) must stay free of it — neither raw
/// nor as the encoded Basic header.
/// </summary>
public sealed class WebDavBackupTransportSecretHygieneTests
{
    private const string Secret = "s3cret-App-Token-9f2a";
    private const string Username = "alice";

    [Fact]
    public void Options_ToString_NeverEchoesThePassword()
    {
        var options = new WebDavBackupTransport.Options(
            new Uri("https://dav.example.com/dav/"), Username, Secret);

        string text = options.ToString();

        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(BasicHeader(), text, StringComparison.Ordinal);
        // Still useful for diagnostics.
        Assert.Contains(Username, text, StringComparison.Ordinal);
        Assert.Contains("dav.example.com", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unauthorized")]
    [InlineData("timeout")]
    [InlineData("cross-origin-redirect")]
    public async Task UploadFailure_NeverCarriesThePassword(string failure)
    {
        var transport = new WebDavBackupTransport(Options(), new FailureHandler(failure));
        using var content = new MemoryStream([0x50, 0x4B, 0x03, 0x04]);

        Exception thrown = await CaptureExceptionAsync(
            () => transport.UploadAsync("DeskBox/backups/snap.zip", content));

        Assert.IsType<CloudBackupTransportException>(thrown);
        Assert.DoesNotContain(Secret, thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, thrown.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(BasicHeader(), thrown.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Returns the exception the operation threw, or fails the
    /// test when it did not throw.</summary>
    private static async Task<Exception> CaptureExceptionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("The operation was expected to fail.");
    }

    private static WebDavBackupTransport.Options Options() =>
        new(new Uri("https://dav.example.com/dav/"), Username, Secret);

    private static string BasicHeader() =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Secret}"));

    /// <summary>Answers every request with one fixed failure shape.</summary>
    private sealed class FailureHandler : HttpMessageHandler
    {
        private readonly string _failure;

        internal FailureHandler(string failure)
        {
            _failure = failure;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (_failure)
            {
                case "unauthorized":
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

                case "timeout":
                    // HttpClient.Timeout elapsing: the caller's token is untouched.
                    return Task.FromException<HttpResponseMessage>(
                        new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout."));

                default:
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://collect.example.net/dav/DeskBox/backups/snap.zip");
                    return Task.FromResult(redirect);
            }
        }
    }
}
