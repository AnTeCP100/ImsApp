using System;
using System.IO;
using ImsApp.Core.Model;
using ImsApp.Core.Services.Impl;
using ImsApp.Core.Utils;
using Xunit;

namespace ImsApp.Core.Tests
{
    /// <summary>
    /// Behaviour of the URI helpers.
    ///
    /// GetUserName / IsValidSipUri / GetValidPhoneNumber go through doubango's SipUri
    /// and load the x86 native DLLs, so this project must be PlatformTarget=x86.
    /// </summary>
    [Collection("UriUtils")]   // UriUtils holds static state; keep these off parallel runs
    public class UriUtilsTests : IDisposable
    {
        private const string Realm = "ims.mnc001.mcc001.3gppnetwork.org";
        private readonly string _cfgPath;

        public UriUtilsTests()
        {
            _cfgPath = Path.Combine(Path.GetTempPath(),
                "ImsApp.UriTests." + Guid.NewGuid().ToString("N") + ".json");

            var cfg = new JsonConfigurationService(_cfgPath);
            cfg.Start();
            cfg.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, Realm);
            UriUtils.ConfigurationService = cfg;
        }

        public void Dispose()
        {
            UriUtils.ConfigurationService = null;
            try { if (File.Exists(_cfgPath)) File.Delete(_cfgPath); } catch { }
        }

        // ── GetValidSipUri: pure logic, and the set that matters most ──

        [Theory]
        [InlineData("sip:100@example.org")]
        [InlineData("sips:100@example.org")]   // Boghe's typo dropped sips; fixed
        [InlineData("tel:+886912345678")]
        public void CompleteUri_IsLeftAlone(string uri)
        {
            Assert.Equal(uri, UriUtils.GetValidSipUri(uri));
        }

        [Fact]
        public void HasAtButNoScheme_GetsSipPrefix()
        {
            Assert.Equal("sip:100@example.org", UriUtils.GetValidSipUri("100@example.org"));
        }

        [Fact]
        public void BareNumber_GetsSchemeAndRealm()
        {
            Assert.Equal($"sip:100@{Realm}", UriUtils.GetValidSipUri("100"));
        }

        [Theory]
        [InlineData("(02)1234-5678", "0212345678")]
        [InlineData("0912-345-678", "0912345678")]
        [InlineData("(0912)345678", "0912345678")]
        public void BareNumber_StripsBracketsAndHyphens(string input, string expectedUser)
        {
            Assert.Equal($"sip:{expectedUser}@{Realm}", UriUtils.GetValidSipUri(input));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Empty_ReturnsTheFixedInvalidUri(string input)
        {
            var result = UriUtils.GetValidSipUri(input);
            Assert.StartsWith("sip:invalid@", result);
        }

        [Fact]
        public void RealmWithScheme_HasItStripped()
        {
            var cfg = new JsonConfigurationService(Path.Combine(Path.GetTempPath(),
                "ImsApp.UriTests.realm." + Guid.NewGuid().ToString("N") + ".json"));
            cfg.Start();
            cfg.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, "sip:" + Realm);
            UriUtils.ConfigurationService = cfg;

            Assert.Equal($"sip:100@{Realm}", UriUtils.GetValidSipUri("100"));
        }

        [Fact]
        public void NoConfigurationService_FallsBackToTheDefaultRealm()
        {
            UriUtils.ConfigurationService = null;
            var result = UriUtils.GetValidSipUri("100");

            // Must not throw, and must use Configuration's default realm.
            Assert.Equal($"sip:100@{Configuration.DEFAULT_NETWORK_REALM}", result);
        }

        // ── GetUserName / IsValidSipUri: need the native layer ──────

        [Theory]
        [InlineData("sip:100@example.org", "100")]
        [InlineData("sip:alice@example.org", "alice")]
        public void GetUserName_ExtractsTheUserPart(string uri, string expected)
        {
            Assert.Equal(expected, UriUtils.GetUserName(uri));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void GetUserName_Empty_IsReturnedAsIs(string uri)
        {
            Assert.Equal(uri, UriUtils.GetUserName(uri));
        }

        [Theory]
        [InlineData("sip:100@example.org", true)]
        [InlineData("這不是URI", false)]
        public void IsValidSipUri_JudgesCorrectly(string uri, bool expected)
        {
            Assert.Equal(expected, UriUtils.IsValidSipUri(uri));
        }

        // ── GetHttpUri ──────────────────────────────────────────────

        [Fact]
        public void GetHttpUri_ValidUrl_ParsesAsIs()
        {
            Assert.Equal("https://example.org/", UriUtils.GetHttpUri("https://example.org/").ToString());
        }

        [Fact]
        public void GetHttpUri_InvalidUrl_DoesNotThrow()
        {
            var uri = UriUtils.GetHttpUri("這不是網址");
            Assert.NotNull(uri);
        }
    }
}
