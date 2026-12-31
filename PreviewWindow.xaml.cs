using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Encodex.Resources;
using Encodex.Services;
using Wpf.Ui.Controls;

namespace Encodex;

/// <summary>Shows what a file's detected encoding decodes to and what the target
/// encoding would emit, so wrong detections surface before the conversion runs.</summary>
public partial class PreviewWindow : FluentWindow
{
    public PreviewWindow(string filePath, string? detectedEncodingName, Encoding targetEncoding)
    {
        InitializeComponent();
        Title = string.Format(Res.Prev_Title, Path.GetFileName(filePath));
        Loaded += (_, _) => LoadPreview(filePath, detectedEncodingName, targetEncoding);
    }

    private void LoadPreview(string filePath, string? detectedEncodingName, Encoding targetEncoding)
    {
        FileNameText.Text = Path.GetFileName(filePath);
        FileNameText.ToolTip = filePath;
        FilePathText.Text = filePath;

        TargetEncodingBadgeText.Text = $"{targetEncoding.EncodingName} (CP {targetEncoding.CodePage})";

        Encoding? sourceEncoding = EncodingDetector.ResolveName(detectedEncodingName);
        SourceEncodingBadgeText.Text = sourceEncoding != null
            ? $"{detectedEncodingName} (CP {sourceEncoding.CodePage})"
            : (detectedEncodingName ?? Res.Prev_Unknown);

        if (sourceEncoding == null)
        {
            ShowWarning(InfoBarSeverity.Error,
                string.Format(Res.Prev_UnknownEncoding, detectedEncodingName ?? Res.Prev_Unknown));
            SourcePreview.Text = Res.Prev_NoPreview;
            TargetPreview.Text = "";
            ByteCountText.Text = "";
            return;
        }

        byte[] head;
        try
        {
            using var stream = File.OpenRead(filePath);
            head = new byte[(int)Math.Min(stream.Length, 8192)];
            int offset = 0;
            while (offset < head.Length)
            {
                int read = stream.Read(head, offset, head.Length - offset);
                if (read == 0)
                    break;
                offset += read;
            }
            if (offset < head.Length)
                Array.Resize(ref head, offset);
        }
        catch (Exception ex)
        {
            ShowWarning(InfoBarSeverity.Error, string.Format(Res.Prev_ReadFailed, ex.Message));
            SourcePreview.Text = "";
            TargetPreview.Text = "";
            ByteCountText.Text = "";
            return;
        }

        // 预览必须与真实转换口径一致：转换端用 ExceptionFallback 严格解码，这里若继续
        // 宽容解码，非法字节会被替换成 '?' 显示为"看似正常"的乱码，用户会误判可以
        // 转换，实际却因解码失败被原样复制。
        var strictSource = (Encoding)sourceEncoding.Clone();
        strictSource.DecoderFallback = DecoderFallback.ExceptionFallback;

        // head 只读取文件前 8192 字节，末尾可能正好切断一个多字节字符。
        // GetString 会把这种截断也算作非法并抛异常；而 GetChars 传 flush: false
        // 会保留末尾未完成的序列、只对完整且非法的序列抛 DecoderFallbackException，
        // 从而既保持严格，又不误伤正常的截断边界。
        // Skip physical BOM bytes exactly as EncodingConverter does, otherwise the
        // preview decodes BOM bytes with a mismatched encoding into "ï»¿" or leaks a
        // leading U+FEFF into TargetPreview's byte dump.
        int bomLength = EncodingDetector.GetPhysicalBomLength(head, head.Length);
        int bodyLength = head.Length - bomLength;

        char[] chars = new char[bodyLength + 1];
        int charCount;
        try
        {
            charCount = strictSource.GetDecoder()
                .GetChars(head, bomLength, bodyLength, chars, 0, flush: false);
        }
        catch (DecoderFallbackException)
        {
            ShowWarning(InfoBarSeverity.Error, Res.Prev_DecodeFailed);
            SourcePreview.Text = "";
            TargetPreview.Text = "";
            ByteCountText.Text = string.Format(Res.Prev_SampleInfo, bodyLength, bomLength);
            return;
        }

        ByteCountText.Text = string.Format(Res.Prev_SampleInfo, bodyLength, bomLength);
        string decoded = new string(chars, 0, charCount);
        SourcePreview.Text = decoded;

        // Strict target: unrepresentable characters surface as a warning instead of
        // silently becoming replacement characters.
        var strict = (Encoding)targetEncoding.Clone();
        strict.EncoderFallback = EncoderFallback.ExceptionFallback;
        try
        {
            var body = strict.GetBytes(decoded);
            var preamble = targetEncoding.GetPreamble();
            var bytes = new byte[preamble.Length + body.Length];
            Array.Copy(preamble, bytes, preamble.Length);
            Array.Copy(body, 0, bytes, preamble.Length, body.Length);
            TargetPreview.Text = HexDump(bytes, 1024);
        }
        catch (EncoderFallbackException)
        {
            ShowWarning(InfoBarSeverity.Warning, Res.Prev_Unrepresentable);
            TargetPreview.Text = "";
        }
    }

    private void ShowWarning(InfoBarSeverity severity, string message)
    {
        PreviewWarningBar.Severity = severity;
        PreviewWarningBar.Message = message;
        PreviewWarningBar.Visibility = Visibility.Visible;
        PreviewWarningBar.IsOpen = true;
    }

    private void WrapCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        SourcePreview.TextWrapping = WrapCheckBox.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }

    private void CopySource_Click(object sender, RoutedEventArgs e) => TryCopy(SourcePreview.Text);

    private void CopyTarget_Click(object sender, RoutedEventArgs e) => TryCopy(TargetPreview.Text);

    private static void TryCopy(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        try
        {
            Clipboard.SetDataObject(text, true);
        }
        catch
        {
            // Clipboard contention with another process is non-fatal for a preview helper.
        }
    }

    /// <summary>Hex editor style dump: 8-digit offset, 16 bytes in two 8-byte groups,
    /// and a printable-ASCII column (non-printable bytes shown as '.').</summary>
    private static string HexDump(byte[] bytes, int maxBytes)
    {
        var sb = new StringBuilder();
        int shown = Math.Min(bytes.Length, maxBytes);
        for (int row = 0; row < shown; row += 16)
        {
            int count = Math.Min(16, shown - row);
            sb.Append(row.ToString("X8")).Append("  ");
            var ascii = new StringBuilder(16);
            for (int col = 0; col < 16; col++)
            {
                if (col == 8)
                    sb.Append(' ');
                if (col < count)
                {
                    byte b = bytes[row + col];
                    sb.Append(b.ToString("X2")).Append(' ');
                    ascii.Append(b is >= 32 and <= 126 ? (char)b : '.');
                }
                else
                {
                    sb.Append("   ");
                }
            }
            sb.Append(' ').Append('|').Append(ascii).Append('|').AppendLine();
        }
        if (bytes.Length > maxBytes)
            sb.AppendLine(string.Format(Res.Prev_Truncated, bytes.Length, maxBytes));
        return sb.ToString();
    }
}
