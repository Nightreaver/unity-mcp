using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using MCPForUnity.Editor.Tools;
using static MCPForUnityTests.Editor.TestUtilities;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManageAssetStoreTests
    {
        // Parameter errors return before any await, so the task is already complete.
        private static JObject Run(JObject @params)
        {
            Task<object> task = ManageAssetStore.HandleCommand(@params);
            Assert.IsTrue(task.IsCompleted, "Expected a synchronous validation result.");
            return ToJObject(task.Result);
        }

        private static int ActiveCalls() =>
            (int)typeof(ManageAssetStore)
                .GetField("_activeCalls", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null);

        [Test]
        public void UnknownAction_ReturnsError()
        {
            var result = Run(new JObject { ["action"] = "explode" });
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result.ToString(), Does.Contain("Unknown action"));
            Assert.AreEqual(0, ActiveCalls(), "Call counter leaked.");
        }

        [TestCase(0)]
        [TestCase(201)]
        public void ListPurchases_PageSizeOutOfRange_ReturnsError(int pageSize)
        {
            var result = Run(new JObject { ["action"] = "list_purchases", ["page_size"] = pageSize });
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result.ToString(), Does.Contain("page_size"));
            Assert.AreEqual(0, ActiveCalls(), "Call counter leaked.");
        }

        [Test]
        public void Download_NonNumericProductId_ReturnsError()
        {
            var result = Run(new JObject { ["action"] = "download", ["product_id"] = "abc" });
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result.ToString(), Does.Contain("must be a number"));
            Assert.AreEqual(0, ActiveCalls(), "Call counter leaked.");
        }
    }
}
