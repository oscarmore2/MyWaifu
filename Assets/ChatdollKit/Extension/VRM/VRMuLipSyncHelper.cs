using System.Collections.Generic;
using UnityEngine;
using uLipSync;
using VRM;
using ChatdollKit.Model;

namespace ChatdollKit.Extension.VRM
{
    public class VRMuLipSyncHelper : uLipSyncHelper
    {
        protected override Dictionary<string, int> GetBlendShapeMap(GameObject avatarObject)
        {
            var blendShapeMap = new Dictionary<string, int>();
            var proxy = avatarObject != null ? avatarObject.GetComponent<VRMBlendShapeProxy>() : null;
            if (proxy == null || proxy.BlendShapeAvatar == null || proxy.BlendShapeAvatar.Clips == null)
            {
                Debug.LogWarning("[VRMuLipSyncHelper] VRMBlendShapeProxy / BlendShapeAvatar 未找到。请把本组件挂在 ModelController 同物体上，并确保 ActivateAvatar 传入的根物体是 VRM 实例根（含 VRMBlendShapeProxy）。");
                blendShapeMap.Add("N", -1);
                blendShapeMap.Add("-", -1);
                return blendShapeMap;
            }

            foreach (var clip in proxy.BlendShapeAvatar.Clips)
            {
                if (clip == null || clip.Values == null || clip.Values.Length == 0)
                {
                    continue;
                }

                var name = clip.BlendShapeName;
                if (name == "A" || name == "I" || name == "U" || name == "E" || name == "O")
                {
                    blendShapeMap[name] = clip.Values[0].Index;
                }
            }

            blendShapeMap.TryAdd("N", -1);
            blendShapeMap.TryAdd("-", -1);
            return blendShapeMap;
        }
    }
}
