using NUnit.Framework;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
    public class ConnectTriggerWatcherTests
    {
        private const string Name = "cb-tank";
        private const string Hash = "c32df5d1d113b318";

        // What "unity-mcp instance list" prints is Name@hash with the 16-char hash.
        [TestCase("cb-tank")]
        [TestCase("CB-TANK")]
        [TestCase("c32d")]
        [TestCase("c32df5d1")]
        [TestCase("c32df5d1d113b318")]
        [TestCase("cb-tank@c32df5d1d113b318")]
        [TestCase("cb-tank@c32df5d1")]
        public void MatchesProject_Accepts(string target)
        {
            Assert.IsTrue(ConnectTriggerWatcher.MatchesProject(target, Name, Hash));
        }

        [TestCase("tank")]
        [TestCase("c32")]
        [TestCase("c32df5d1d113b3189")]
        [TestCase("other@c32df5d1")]
        [TestCase("cb-tank@ffff")]
        [TestCase("cb-tank@")]
        public void MatchesProject_Rejects(string target)
        {
            Assert.IsFalse(ConnectTriggerWatcher.MatchesProject(target, Name, Hash));
        }

        [Test]
        public void AutoConnectEnabled_IsPerProject_WithGlobalFallback()
        {
            const string globalKey = "MCPForUnity.AutoConnectOnServerStart";
            string projectKey = ProjectIdentityUtility.GetProjectScopedKey(globalKey);
            bool hadGlobal = EditorPrefs.HasKey(globalKey), hadProject = EditorPrefs.HasKey(projectKey);
            bool oldGlobal = EditorPrefs.GetBool(globalKey), oldProject = EditorPrefs.GetBool(projectKey);
            try
            {
                EditorPrefs.DeleteKey(projectKey);
                EditorPrefs.SetBool(globalKey, true);
                Assert.IsTrue(ConnectTriggerWatcher.AutoConnectEnabled, "Falls back to the machine-wide value.");

                ConnectTriggerWatcher.AutoConnectEnabled = false;
                Assert.IsFalse(ConnectTriggerWatcher.AutoConnectEnabled);
                Assert.IsTrue(EditorPrefs.GetBool(globalKey), "Writing must not change other projects.");
            }
            finally
            {
                if (hadGlobal) EditorPrefs.SetBool(globalKey, oldGlobal); else EditorPrefs.DeleteKey(globalKey);
                if (hadProject) EditorPrefs.SetBool(projectKey, oldProject); else EditorPrefs.DeleteKey(projectKey);
            }
        }
    }
}
