using System;
using System.IO;
using ImsApp.Core.Model;
using ImsApp.Core.Services.Impl;
using Xunit;

namespace ImsApp.Core.Tests
{
    /// <summary>
    /// Behaviour of the configuration service that replaces Boghe's IsolatedStorage
    /// version. These touch neither the network nor the native layer, so they suit CI.
    /// </summary>
    public class JsonConfigurationServiceTests : IDisposable
    {
        private readonly string _path;

        public JsonConfigurationServiceTests()
        {
            _path = Path.Combine(Path.GetTempPath(),
                "ImsApp.Tests." + Guid.NewGuid().ToString("N") + ".json");
        }

        public void Dispose()
        {
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        }

        private JsonConfigurationService New()
        {
            var c = new JsonConfigurationService(_path);
            c.Start();
            return c;
        }

        // ── Reading defaults ────────────────────────────────────────

        [Fact]
        public void UnsetString_ReturnsDefault()
        {
            var c = New();
            Assert.Equal("fallback",
                c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, "fallback"));
        }

        [Fact]
        public void UnsetInt_ReturnsDefault()
        {
            var c = New();
            Assert.Equal(5060,
                c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, 5060));
        }

        [Fact]
        public void UnsetBool_ReturnsDefault()
        {
            var c = New();
            Assert.True(c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.SIGCOMP, true));
            Assert.False(c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.SIGCOMP, false));
        }

        // ── Round trip ──────────────────────────────────────────────

        [Theory]
        [InlineData("ims.mnc001.mcc001.3gppnetwork.org")]
        [InlineData("")]
        [InlineData("含中文與符號 !@#$%^&*()")]
        public void String_RoundTrips(string value)
        {
            var c = New();
            c.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, value);
            Assert.Equal(value,
                c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, "不該是這個"));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(5060)]
        [InlineData(-1)]
        [InlineData(int.MaxValue)]
        public void Int_RoundTrips(int value)
        {
            var c = New();
            c.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, value);
            Assert.Equal(value,
                c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, -999));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Bool_RoundTrips(bool value)
        {
            var c = New();
            c.Set(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_SEC_AGREE, value);
            Assert.Equal(value,
                c.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_SEC_AGREE, !value));
        }

        // ── Persistence ─────────────────────────────────────────────

        [Fact]
        public void SavedValues_SurviveANewInstance()
        {
            var c1 = New();
            c1.Set(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.IMPU, "sip:100@example.org");
            c1.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, 4060);
            Assert.True(c1.Save());

            var c2 = new JsonConfigurationService(_path);
            Assert.True(c2.Start());

            Assert.Equal("sip:100@example.org",
                c2.Get(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.IMPU, null));
            Assert.Equal(4060,
                c2.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, -1));
        }

        [Fact]
        public void Stop_WritesTheFile()
        {
            var c = New();
            c.Set(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.IMPI, "100@example.org");
            Assert.True(c.Stop());
            Assert.True(File.Exists(_path));
        }

        [Fact]
        public void SameKeyInDifferentSections_DoesNotCollide()
        {
            var c = New();
            c.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.ENABLED, "network-value");
            c.Set(Configuration.ConfFolder.XCAP, Configuration.ConfEntry.ENABLED, "xcap-value");

            Assert.Equal("network-value",
                c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.ENABLED, null));
            Assert.Equal("xcap-value",
                c.Get(Configuration.ConfFolder.XCAP, Configuration.ConfEntry.ENABLED, null));
        }

        // ── Resilience ──────────────────────────────────────────────

        [Fact]
        public void CorruptFile_StartReturnsFalseWithoutThrowing()
        {
            File.WriteAllText(_path, "{ 這不是合法的 JSON ");

            var c = new JsonConfigurationService(_path);
            Assert.False(c.Start());

            // Still usable; it just returns defaults.
            Assert.Equal("預設",
                c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, "預設"));
        }

        [Fact]
        public void WrongType_FallsBackToDefault()
        {
            var c = New();
            c.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, "not-a-number");

            Assert.Equal(9999,
                c.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT, 9999));
        }

        [Fact]
        public void Changing_RaisesTheEvent()
        {
            var c = New();
            int fired = 0;
            c.onConfigurationEvent += (s, e) => fired++;

            c.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, "a");
            c.Set(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM, "b");

            Assert.Equal(2, fired);
        }
    }
}
