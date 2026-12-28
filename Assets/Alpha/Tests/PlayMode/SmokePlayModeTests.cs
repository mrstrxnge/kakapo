using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Alpha.Tests.PlayMode
{
    public class SmokePlayModeTests
    {
        [UnityTest]
        public IEnumerator PlayMode_Runs_WithGraphics()
        {
            var go = new GameObject("smoke");
            yield return null;
            Assert.IsNotNull(go);
            Debug.Log("SMOKE graphicsDevice=" + SystemInfo.graphicsDeviceName + " type=" + SystemInfo.graphicsDeviceType +
                      " asyncReadback=" + SystemInfo.supportsAsyncGPUReadback + " method=" + SystemInfo.graphicsDeviceVersion);
            Object.Destroy(go);
        }
    }
}
