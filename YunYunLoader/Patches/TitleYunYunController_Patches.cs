using App.Title;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Localization.Components;
using UnityEngine.UI;
using UVMBinding.Binders;

namespace YunYunLoader.Patches
{
    [HarmonyPatch(typeof(TitleYunYunController), "Start")]
    public class TitleYunYunController_Start
    {
        // utilize the title screen YunYun GameObject to help add our version watermark to the title screen
        // has some node traversal hacks, but it works
        // UITitleBase doesn't implement IBindUIControl like UIScoreList does so we can't reuse that patch method
        private static void Postfix(TitleYunYunController __instance)
        {
            // UITitleBase/Contents/DefaultChara/YunYun/Frame..TitleYunYun
            // UIHelp/Contents/TitleCharaSet/DefaultChara/YunYun/Frame/TitleYunYun

            // DefaultChara/YunYun/TitleYunYun
            Transform? defaultChara = __instance.transform.parent?.parent;
            if (defaultChara == null)
                return;

            // scaffold upward in the tree to find the Contents parent
            // the title UIs all have one, it's usually only 1-2 away but the layout differs between them
            // TitleYunYun is also used by story cutscene layouts, which have no Contents at all
            // therefore we also stop at the root to prevent an infinite loop
            Transform? contents = defaultChara.parent;
            while (contents != null && contents.name != "Contents")
                contents = contents.parent;

            // not a title UI, so there's nothing to add a watermark to
            if (contents == null)
                return;

            // DefaultChara/TextFrame/Text
            if (defaultChara.childCount < 2 || defaultChara.GetChild(1).childCount < 1)
            {
                Plugin.Log.LogError("Failed to find DefaultChara/TextFrame/Text.");
                return;
            }
            Transform text = defaultChara.GetChild(1).GetChild(0);

            GameObject watermark = Object.Instantiate(text.gameObject, contents);
            // we don't need localization for the watermark
            LocalizeStringBinder b = watermark.GetComponent<LocalizeStringBinder>();
            if (b != null) Object.Destroy(b);
            LocalizeStringEvent e = watermark.GetComponent<LocalizeStringEvent>();
            if (e != null) Object.Destroy(e);
            watermark.GetComponent<Text>().text = "YunYunLoader v1.5.0";
            watermark.transform.position = new Vector3(2.925f, -1.85f, 100f);
        }
    }
}