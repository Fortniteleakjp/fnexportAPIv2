using System.Collections.Generic;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace FortnitePorting.Swagger;

/// <summary>Localizes the controller tag descriptions in the Japanese and English OpenAPI documents.</summary>
public sealed class LocalizedDocumentFilter : IDocumentFilter
{
    private static readonly Dictionary<string, (string Ja, string En)> Tags = new()
    {
        ["Files"] = ("仮想ファイルの一覧と絞り込み。", "Virtual file listing and filters."),
        ["Export"] = ("アセットのJSON・画像・音声エクスポートと表形式の出力。", "Asset JSON/image/audio export and table output."),
        ["Items"] = ("アイテム接頭辞によるアセット一覧とプロパティ抽出。", "Item asset listing and property extraction by name prefix."),
        ["Cosmetics"] = ("PAK単位および全マウントPAK横断のコスメ抽出。", "Cosmetic extraction scoped to one PAK or across all mounted PAKs."),
        ["Search"] = ("ファイルパスとアセット・設定内容の検索。", "Search across file paths and asset/config contents."),
        ["FullTextSearch"] = ("全ファイル内の文字列をビルドごとの事前インデックスで高速検索（バージョン指定・追加ファイルのみ対応）。", "Fast full-text search over every file from a per-build prebuilt index (build selection, added-files-only filter)."),
        ["Mappings"] = ("UEFNのDLLから.usmapを生成し、保存済みマッピングを配信。", "Generate .usmap mappings from installed UEFN DLLs and serve stored mappings."),
        ["Aes"] = ("ローカル実行環境でのAESキー抽出・適用。", "AES key extraction and application in the local process."),
        ["Local"] = ("このPCにインストール済みのFortniteの検出・マウント・解放。", "Detecting, mounting and freeing Fortnite installations already on this machine."),
        ["Pak"] = ("登録済みPAK/UTOCのメタデータと、マウント済みアーカイブの内容。", "Registered PAK/UTOC metadata and mounted archive contents."),
        ["Config"] = ("読み込み済みINIファイルの一覧と設定値検索。", "Loaded INI file listing and configuration lookup."),
        ["Build"] = ("配信中のFortniteビルドの確認と最新ビルドへの再読み込み。", "Current Fortnite build status and reload onto the newest build."),
        ["Assets"] = ("アセット間のハード参照・ソフト参照の解析。", "Hard and soft reference inspection between assets."),
        ["Backup"] = ("現在のビルドのファイル一覧をFModelの.fbkp形式で配信。", "Serves the mounted build's file list as an FModel .fbkp backup."),
        ["Localization"] = ("locresの統合テーブル、Key解決、表示文字列からの逆引き。", "Merged .locres tables, key resolution and reverse lookup."),
        ["Update"] = ("GitHubリリースとの比較と、最新版への自動更新。", "Comparison against GitHub releases and self-update to the newest one."),
        ["Versions"] = ("過去のビルドのアーカイブと、ビルドを指定したファイル読み取り。", "The archive of previously served builds, and reading files from a build you name."),
        ["Changes"] = ("ビルド間の正確な変更リスト（ファイルパスと変わった行）。", "The exact changelist between two builds: file paths and changed lines.")
    };

    public void Apply(OpenApiDocument document, DocumentFilterContext context)
    {
        if (document.Tags == null) return;
        var isJa = context.DocumentName == "ja";
        foreach (var tag in document.Tags)
        {
            if (tag is OpenApiTag openApiTag && openApiTag.Name != null && Tags.TryGetValue(openApiTag.Name, out var description))
            {
                openApiTag.Description = isJa ? description.Ja : description.En;
            }
        }
    }
}
