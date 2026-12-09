#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

/// <summary>
/// Quick fix for pink sample materials in URP: switches the selected materials to URP Simple Lit
/// and carries over the main texture and colour. Put this file in an Editor folder.
/// Usage: select materials in the Project window, then Tools > Convert Selected Materials To URP.
/// </summary>
public static class ConvertMaterialsToURP
{
    private const string TargetShaderName = "Universal Render Pipeline/Simple Lit";

    [MenuItem("Tools/Convert Selected Materials To URP")]
    private static void ConvertSelected()
    {
        Shader target = Shader.Find(TargetShaderName);
        if (target == null)
        {
            Debug.LogError($"[URP Convert] Shader \"{TargetShaderName}\" not found. Is URP installed and active?");
            return;
        }

        Object[] selection = Selection.GetFiltered(typeof(Material), SelectionMode.DeepAssets);
        int converted = 0;

        foreach (Object item in selection)
        {
            Material material = (Material)item;
            if (material.shader == target)
                continue;

            // Read before switching shaders, the property names differ.
            Texture mainTexture = material.HasProperty("_MainTex") ? material.GetTexture("_MainTex") : null;
            Color color = material.HasProperty("_Color") ? material.GetColor("_Color") : Color.white;

            Undo.RecordObject(material, "Convert Material To URP");
            material.shader = target;

            if (mainTexture != null)
                material.SetTexture("_BaseMap", mainTexture);
            material.SetColor("_BaseColor", color);

            EditorUtility.SetDirty(material);
            converted++;
        }

        AssetDatabase.SaveAssets();
        Debug.Log($"[URP Convert] Converted {converted} of {selection.Length} selected materials.");
    }
}
#endif
