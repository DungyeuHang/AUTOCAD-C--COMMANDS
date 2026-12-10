using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.Windows;
using Autodesk.Windows;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using WF = System.Windows.Forms;
using Media = System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;


namespace AUTOCAD_COMMANDS
{

    // ======================================================
    // TT_TEXT_CHANGE_5
    // Mục đích: lấy nội dung text gốc và thay nội dung cho các text height = 5 trong vùng chọn.
    // Lưu ý: chỉ đổi nội dung, không đổi layer/style/height/rotation.
    // Có hỗ trợ PickFirst để dùng FILTER trước rồi gọi lệnh.
    // ======================================================
    public class TextSyncCommands
    {
        // Flow:
        // 1. Chọn text mới (text gốc).
        // 2. Quét vùng text đích hoặc dùng PickFirst.
        // 3. Lọc DBText/MText là tên đơn hàng rồi thay bằng nội dung text mới.
        [CommandMethod("TT_TEXT_CHANGE_5", CommandFlags.UsePickSet)]
        public void SyncTextHeightFiveContent()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
            {
                return;
            }

            Editor ed = doc.Editor;
            Database db = doc.Database;
            ObjectId[] targetIds = TryConsumePickFirst(ed);

            if (targetIds != null && targetIds.Length > 0)
            {
                ed.WriteMessage(
                    $"\nTT_TEXT_CHANGE_5: dùng {targetIds.Length} đối tượng PickFirst đã chọn sẵn.");
            }

            PromptEntityOptions sourceOptions =
                new PromptEntityOptions("\nChọn text gốc: ");
            sourceOptions.SetRejectMessage("\nChỉ hỗ trợ DBText hoặc MText.");
            sourceOptions.AddAllowedClass(typeof(DBText), true);
            sourceOptions.AddAllowedClass(typeof(MText), true);

            PromptEntityResult sourceResult = ed.GetEntity(sourceOptions);
            if (sourceResult.Status != PromptStatus.OK)
            {
                return;
            }

            object previousSelectionOffscreen = null;

            try
            {
                previousSelectionOffscreen = Application.GetSystemVariable("SELECTIONOFFSCREEN");
                Application.SetSystemVariable("SELECTIONOFFSCREEN", 2);

                PromptSelectionOptions selectionOptions = new PromptSelectionOptions
                {
                    MessageForAdding = "\nQuét chọn vùng có text cần đổi nội dung: "
                };

                if (targetIds == null || targetIds.Length == 0)
                {
                    PromptSelectionResult selectionResult =
                        PromptForSelection(ed, selectionOptions.MessageForAdding);
                    if (selectionResult.Status != PromptStatus.OK || selectionResult.Value == null)
                    {
                        return;
                    }

                    targetIds = selectionResult.Value.GetObjectIds();
                }

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    Entity sourceEntity =
                        tr.GetObject(sourceResult.ObjectId, OpenMode.ForRead) as Entity;
                    if (sourceEntity == null)
                    {
                        return;
                    }

                    TextSyncPayload payload = GetTextSyncPayload(sourceEntity);
                    if (!payload.IsValid)
                    {
                        ed.WriteMessage("\nKhông đọc được nội dung text gốc.");
                        return;
                    }

                    int replacedCount = 0;
                    int matchedCount = 0;

                    foreach (ObjectId objectId in targetIds)
                    {
                        if (objectId.IsNull)
                        {
                            continue;
                        }

                        Entity entity =
                            tr.GetObject(objectId, OpenMode.ForRead) as Entity;
                        if (entity == null)
                        {
                            continue;
                        }

                        if (!TryGetPlainText(entity, out string existingText) ||
                            !(OrderNameRegex.IsMatch(existingText) ||
                              string.Equals(existingText.Trim(), "DDD", StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        matchedCount++;

                        if (objectId == sourceResult.ObjectId)
                        {
                            continue;
                        }

                        entity.UpgradeOpen();

                        if (entity is DBText dbText)
                        {
                            if (!string.Equals(dbText.TextString, payload.PlainText, StringComparison.Ordinal))
                            {
                                dbText.TextString = payload.PlainText;
                                replacedCount++;
                            }
                        }
                        else if (entity is MText mText)
                        {
                            string desiredContent = payload.MTextContents ?? payload.PlainText;
                            if (!string.Equals(mText.Contents, desiredContent, StringComparison.Ordinal))
                            {
                                mText.Contents = desiredContent;
                                replacedCount++;
                            }
                        }
                    }

                    tr.Commit();

                    ed.WriteMessage(
                        $"\nTT_TEXT_CHANGE_5: đã đổi nội dung {replacedCount} text (lọc được {matchedCount} text là tên đơn hàng dạng LỆNH-ĐƠN.THÁNG.TÊN).");
                }
            }
            finally
            {
                if (previousSelectionOffscreen != null)
                {
                    Application.SetSystemVariable("SELECTIONOFFSCREEN", previousSelectionOffscreen);
                }
            }
        }

        // ======================================================
        // TT_TEXT_CHANGE_5_SHORT
        // Giống TT_TEXT_CHANGE_5 nhưng dành cho chữ khắc RÚT GỌN (bỏ tên đại lý):
        //   Tên đầy đủ : 134-110.12.HAIQUAN      -> rút gọn 134-110.12
        //                134-110.12.HAIQUAN-2    -> rút gọn 134-110.12-2
        // Flow:
        // 1. Chọn text gốc (dạng đầy đủ hoặc dạng rút gọn đều được).
        // 2. Quét vùng text đích hoặc dùng PickFirst.
        // 3. Chỉ lọc các text dạng rút gọn LỆNH-ĐƠN.THÁNG[-SỐ BỘ] (hoặc "DDD")
        //    rồi thay bằng dạng rút gọn tương ứng của text gốc.
        // Lệnh cũ TT_TEXT_CHANGE_5 giữ nguyên, không bị ảnh hưởng.
        // ======================================================
        [CommandMethod("TT_TEXT_CHANGE_5_SHORT", CommandFlags.UsePickSet)]
        public void SyncShortOrderTextContent()
        {
            const string cmdName = "TT_TEXT_CHANGE_5_SHORT";

            Document doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null)
            {
                return;
            }

            Editor ed = doc.Editor;
            Database db = doc.Database;
            ObjectId[] targetIds = TryConsumePickFirst(ed);

            if (targetIds != null && targetIds.Length > 0)
            {
                ed.WriteMessage(
                    $"\n{cmdName}: dùng {targetIds.Length} đối tượng PickFirst đã chọn sẵn.");
            }

            PromptEntityOptions sourceOptions =
                new PromptEntityOptions("\nChọn text gốc (tên đầy đủ hoặc rút gọn): ");
            sourceOptions.SetRejectMessage("\nChỉ hỗ trợ DBText hoặc MText.");
            sourceOptions.AddAllowedClass(typeof(DBText), true);
            sourceOptions.AddAllowedClass(typeof(MText), true);

            PromptEntityResult sourceResult = ed.GetEntity(sourceOptions);
            if (sourceResult.Status != PromptStatus.OK)
            {
                return;
            }

            object previousSelectionOffscreen = null;

            try
            {
                previousSelectionOffscreen = Application.GetSystemVariable("SELECTIONOFFSCREEN");
                Application.SetSystemVariable("SELECTIONOFFSCREEN", 2);

                string shortText = null;
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    Entity sourceEntity =
                        tr.GetObject(sourceResult.ObjectId, OpenMode.ForRead) as Entity;
                    if (sourceEntity != null &&
                        TryGetPlainText(sourceEntity, out string sourceText))
                    {
                        TryBuildShortOrderName(sourceText, out shortText);
                    }

                    tr.Commit();
                }

                if (string.IsNullOrEmpty(shortText))
                {
                    ed.WriteMessage(
                        "\nText gốc không đúng cấu trúc LỆNH-ĐƠN.THÁNG.TÊN[-SỐ BỘ] hoặc LỆNH-ĐƠN.THÁNG[-SỐ BỘ].");
                    return;
                }

                ed.WriteMessage($"\n{cmdName}: nội dung rút gọn mới = \"{shortText}\".");

                if (targetIds == null || targetIds.Length == 0)
                {
                    PromptSelectionResult selectionResult =
                        PromptForSelection(ed, "\nQuét chọn vùng có text rút gọn cần đổi nội dung: ");
                    if (selectionResult.Status != PromptStatus.OK || selectionResult.Value == null)
                    {
                        return;
                    }

                    targetIds = selectionResult.Value.GetObjectIds();
                }

                ReplaceShortOrderTexts(db, ed, cmdName, sourceResult.ObjectId, targetIds, shortText);
            }
            finally
            {
                if (previousSelectionOffscreen != null)
                {
                    Application.SetSystemVariable("SELECTIONOFFSCREEN", previousSelectionOffscreen);
                }
            }
        }

        private static void ReplaceShortOrderTexts(
            Database db,
            Editor ed,
            string cmdName,
            ObjectId sourceId,
            ObjectId[] targetIds,
            string shortText)
        {
            int replacedCount = 0;
            int matchedCount = 0;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                foreach (ObjectId objectId in targetIds)
                {
                    if (objectId.IsNull || objectId == sourceId)
                    {
                        continue;
                    }

                    Entity entity = tr.GetObject(objectId, OpenMode.ForRead) as Entity;
                    if (entity == null ||
                        !TryGetPlainText(entity, out string existingText))
                    {
                        continue;
                    }

                    string trimmed = existingText.Trim();
                    if (!(ShortOrderNameRegex.IsMatch(trimmed) ||
                          string.Equals(trimmed, "DDD", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    matchedCount++;

                    if (string.Equals(trimmed, shortText, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    entity.UpgradeOpen();

                    if (entity is DBText dbText)
                    {
                        dbText.TextString = shortText;
                        replacedCount++;
                    }
                    else if (entity is MText mText)
                    {
                        // Giữ định dạng MText nếu nội dung cũ nằm nguyên trong Contents.
                        string contents = mText.Contents ?? string.Empty;
                        int index = contents.IndexOf(trimmed, StringComparison.Ordinal);
                        mText.Contents = index >= 0
                            ? contents.Substring(0, index) + shortText + contents.Substring(index + trimmed.Length)
                            : shortText;
                        replacedCount++;
                    }
                }

                tr.Commit();
            }

            ed.WriteMessage(
                $"\n{cmdName}: đã đổi nội dung {replacedCount} text (lọc được {matchedCount} text rút gọn dạng LỆNH-ĐƠN.THÁNG[-SỐ BỘ]).");
        }

        // Dạng rút gọn: LỆNH-ĐƠN.THÁNG[-SỐ BỘ], ví dụ 134-110.12 hoặc 134-110.12-2.
        // Neo cả đầu và cuối chuỗi để không bắt nhầm tên đầy đủ (có .TÊN phía sau).
        private static readonly Regex ShortOrderNameRegex =
            new Regex(@"^\s*(\d+)\s*-\s*(\d+)\s*\.\s*(\d+)(?:\s*-\s*(\d+))?\s*$", RegexOptions.Compiled);

        // Dạng đầy đủ: LỆNH-ĐƠN.THÁNG.TÊN[-SỐ BỘ], ví dụ 134-110.12.HAIQUAN-2.
        private static readonly Regex FullOrderNameRegex =
            new Regex(@"^\s*(\d+)\s*-\s*(\d+)\s*\.\s*(\d+)\s*\.\s*(\S.*?)(?:\s*-\s*(\d+))?\s*$", RegexOptions.Compiled);

        // Từ text gốc (đầy đủ hoặc rút gọn) -> chuỗi rút gọn chuẩn LỆNH-ĐƠN.THÁNG[-SỐ BỘ].
        private static bool TryBuildShortOrderName(string text, out string shortText)
        {
            shortText = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            Match match = ShortOrderNameRegex.Match(text);
            string suffix;
            if (match.Success)
            {
                suffix = match.Groups[4].Success ? match.Groups[4].Value : null;
            }
            else
            {
                match = FullOrderNameRegex.Match(text);
                if (!match.Success)
                {
                    return false;
                }

                suffix = match.Groups[5].Success ? match.Groups[5].Value : null;
            }

            shortText = $"{match.Groups[1].Value}-{match.Groups[2].Value}.{match.Groups[3].Value}";
            if (!string.IsNullOrEmpty(suffix))
            {
                shortText += "-" + suffix;
            }

            return true;
        }

        private static ObjectId[] TryConsumePickFirst(Editor ed)
        {
            PromptSelectionResult impliedResult = ed.SelectImplied();
            if (impliedResult.Status != PromptStatus.OK || impliedResult.Value == null)
            {
                return null;
            }

            ObjectId[] objectIds = impliedResult.Value.GetObjectIds();
            if (objectIds == null || objectIds.Length == 0)
            {
                return null;
            }

            ed.SetImpliedSelection(Array.Empty<ObjectId>());
            return objectIds;
        }

        private static PromptSelectionResult PromptForSelection(Editor ed, string message)
        {
            while (true)
            {
                PromptSelectionOptions options = new PromptSelectionOptions
                {
                    MessageForAdding = message
                };

                PromptSelectionResult result = ed.GetSelection(options);
                if (result.Status == PromptStatus.OK && result.Value != null && result.Value.Count > 0)
                {
                    return result;
                }

                if (result.Status == PromptStatus.Cancel)
                {
                    return result;
                }

                ed.WriteMessage("\nChưa chọn được đối tượng hợp lệ, hãy chọn lại.");
            }
        }

        private static TextSyncPayload GetTextSyncPayload(Entity entity)
        {
            // DBText dùng TextString, MText dùng Contents.
            // Payload giữ cả plain text và MText content để hạn chế mất format MText.
            if (entity is DBText dbText)
            {
                return new TextSyncPayload(dbText.TextString, dbText.TextString);
            }

            if (entity is MText mText)
            {
                return new TextSyncPayload(mText.Text, mText.Contents);
            }

            return TextSyncPayload.Invalid;
        }

        // Tên đơn hàng: LỆNH-ĐƠN.THÁNG.TÊN[-SỐ BỘ], ví dụ 56-369.2.HOANGPHAT-8.
        // Chỉ cần nhận ra đầu chuỗi "số-số.số." và có ít nhất 1 ký tự tên phía sau.
        private static readonly Regex OrderNameRegex =
            new Regex(@"^\s*\d+\s*-\s*\d+\s*\.\s*\d+\s*\.\s*\S", RegexOptions.Compiled);

        private static bool TryGetPlainText(Entity entity, out string text)
        {
            // Chỉ xử lý text chọn trực tiếp.
            // Text nằm trong block không được bóc ra ở lệnh này.
            if (entity is DBText dbText)
            {
                text = dbText.TextString;
                return true;
            }

            if (entity is MText mText)
            {
                text = mText.Text;
                return true;
            }

            text = null;
            return false;
        }

        private readonly struct TextSyncPayload
        {
            public static readonly TextSyncPayload Invalid =
                new TextSyncPayload(string.Empty, null);

            public TextSyncPayload(string plainText, string mTextContents)
            {
                PlainText = plainText ?? string.Empty;
                MTextContents = mTextContents;
            }

            public string PlainText { get; }

            public string MTextContents { get; }

            public bool IsValid => !string.IsNullOrEmpty(PlainText) || MTextContents != null;
        }
    }
}
