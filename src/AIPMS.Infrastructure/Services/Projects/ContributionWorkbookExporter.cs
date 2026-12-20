using System;
using System.IO;
using System.Linq;
using AIPMS.Application.Features.Contributions.Abstractions;
using AIPMS.Application.Features.Contributions.DTOs;
using ClosedXML.Excel;

namespace AIPMS.Infrastructure.Services.Projects;

public sealed class ContributionWorkbookExporter : IContributionWorkbookExporter
{
    public byte[] Export(long projectId, ContributionSummaryDto summary, bool isSnapshot)
    {
        using var book = new XLWorkbook();
        var sheet = book.AddWorksheet("Thong ke dong gop");

        string[] headers =
        [
            "STT",
            "Mã TV",
            "Họ và tên",
            "Công việc hoàn tất",
            "Công việc được giao",
            "Báo cáo đã nộp",
            "Cuộc họp tham gia",
            "Bản nộp hoàn tất",
            "Tệp tải lên",
            "Tổng minh chứng",
            "Điểm hoạt động",
            "Tỷ trọng nhóm (%)",
            "Đúng hạn (%)",
            "Tỷ lệ làm lại (%)"
        ];
        double[] widths = [7, 11, 28, 16, 16, 15, 16, 16, 13, 16, 16, 18, 15, 16];
        var colCount = headers.Length;

        // Title banner
        var titleRange = sheet.Range(1, 1, 1, colCount);
        titleRange.Merge();
        sheet.Cell(1, 1).Value = $"BÁO CÁO THỐNG KÊ ĐÓNG GÓP NHÓM — ĐỒ ÁN #{projectId}";
        titleRange.Style.Font.FontName = "Calibri";
        titleRange.Style.Font.FontSize = 14;
        titleRange.Style.Font.Bold = true;
        titleRange.Style.Font.FontColor = XLColor.FromHtml("#0F172A");
        titleRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#EFF6FF");
        titleRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        titleRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        titleRange.Style.Alignment.Indent = 1;
        sheet.Row(1).Height = 32;

        // Metadata subtitle
        var vnNow = DateTime.UtcNow.AddHours(7);
        var sourceLabel = isSnapshot && summary.SnapshotAt.HasValue
            ? $"Bản tổng hợp cố định ({summary.SnapshotAt.Value.AddHours(7):dd/MM/yyyy HH:mm} UTC+7)"
            : "Dữ liệu trực tiếp";
        var subRange = sheet.Range(2, 1, 2, colCount);
        subRange.Merge();
        sheet.Cell(2, 1).Value = $"Xuất lúc: {vnNow:dd/MM/yyyy HH:mm} (UTC+7)   ·   Nguồn: {sourceLabel}   ·   Số thành viên: {summary.Members.Count}";
        subRange.Style.Font.FontName = "Calibri";
        subRange.Style.Font.FontSize = 10;
        subRange.Style.Font.Italic = true;
        subRange.Style.Font.FontColor = XLColor.FromHtml("#475569");
        subRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        subRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        subRange.Style.Alignment.Indent = 1;
        sheet.Row(2).Height = 22;

        sheet.Row(3).Height = 8;

        // Table Header (Row 4)
        const int headerRow = 4;
        for (var c = 1; c <= colCount; c++)
        {
            sheet.Cell(headerRow, c).Value = headers[c - 1];
            sheet.Column(c).Width = widths[c - 1];
        }
        var headerRange = sheet.Range(headerRow, 1, headerRow, colCount);
        headerRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#1D4ED8");
        headerRange.Style.Font.FontColor = XLColor.White;
        headerRange.Style.Font.Bold = true;
        headerRange.Style.Font.FontName = "Calibri";
        headerRange.Style.Font.FontSize = 11;
        headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        headerRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        headerRange.Style.Alignment.WrapText = true;
        sheet.Row(headerRow).Height = 34;

        // Data Rows
        var members = summary.Members;
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            var rowNum = headerRow + 1 + i;
            if ((i + 1) % 2 == 0)
            {
                sheet.Range(rowNum, 1, rowNum, colCount).Style.Fill.BackgroundColor = XLColor.FromHtml("#F8FAFC");
            }

            sheet.Cell(rowNum, 1).Value = i + 1;
            sheet.Cell(rowNum, 2).Value = m.UserId;
            sheet.Cell(rowNum, 3).Style.NumberFormat.Format = "@";
            sheet.Cell(rowNum, 3).Value = m.DisplayName;
            sheet.Cell(rowNum, 4).Value = m.CompletedTasks;
            sheet.Cell(rowNum, 5).Value = m.AssignedTasks;
            sheet.Cell(rowNum, 6).Value = m.SubmittedReports;
            sheet.Cell(rowNum, 7).Value = m.AttendedMeetings;
            sheet.Cell(rowNum, 8).Value = m.SubmittedDeliverableVersions;
            sheet.Cell(rowNum, 9).Value = m.UploadedFiles;
            sheet.Cell(rowNum, 10).Value = m.EvidenceCount;
            sheet.Cell(rowNum, 11).Value = Math.Round(m.ActivityScore, 2);
            sheet.Cell(rowNum, 11).Style.NumberFormat.Format = "0.0";
            sheet.Cell(rowNum, 12).Value = Math.Round(m.TeamSharePercent, 1);
            sheet.Cell(rowNum, 12).Style.NumberFormat.Format = "0.0\"%\"";

            if (m.OnTimeRate.HasValue)
            {
                sheet.Cell(rowNum, 13).Value = Math.Round(m.OnTimeRate.Value, 1);
                sheet.Cell(rowNum, 13).Style.NumberFormat.Format = "0.0\"%\"";
            }
            else
            {
                sheet.Cell(rowNum, 13).Value = "—";
            }

            if (m.ReworkRate.HasValue)
            {
                sheet.Cell(rowNum, 14).Value = Math.Round(m.ReworkRate.Value, 1);
                sheet.Cell(rowNum, 14).Style.NumberFormat.Format = "0.0\"%\"";
            }
            else
            {
                sheet.Cell(rowNum, 14).Value = "—";
            }

            sheet.Cell(rowNum, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            sheet.Cell(rowNum, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            sheet.Cell(rowNum, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            for (var c = 4; c <= colCount; c++)
            {
                sheet.Cell(rowNum, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
            }
            sheet.Row(rowNum).Height = 26;
        }

        // Summary / Total Row
        var totalRow = headerRow + 1 + members.Count;
        sheet.Range(totalRow, 1, totalRow, 3).Merge();
        sheet.Cell(totalRow, 1).Value = "Tổng cộng / Trung bình nhóm";
        sheet.Cell(totalRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        sheet.Cell(totalRow, 4).Value = members.Sum(m => m.CompletedTasks);
        sheet.Cell(totalRow, 5).Value = members.Sum(m => m.AssignedTasks);
        sheet.Cell(totalRow, 6).Value = members.Sum(m => m.SubmittedReports);
        sheet.Cell(totalRow, 7).Value = members.Sum(m => m.AttendedMeetings);
        sheet.Cell(totalRow, 8).Value = members.Sum(m => m.SubmittedDeliverableVersions);
        sheet.Cell(totalRow, 9).Value = members.Sum(m => m.UploadedFiles);
        sheet.Cell(totalRow, 10).Value = members.Sum(m => m.EvidenceCount);
        sheet.Cell(totalRow, 11).Value = Math.Round(members.Sum(m => m.ActivityScore), 2);
        sheet.Cell(totalRow, 11).Style.NumberFormat.Format = "0.0";
        sheet.Cell(totalRow, 12).Value = Math.Round(members.Sum(m => m.TeamSharePercent), 1);
        sheet.Cell(totalRow, 12).Style.NumberFormat.Format = "0.0\"%\"";

        var onTimeValues = members.Where(m => m.OnTimeRate.HasValue).Select(m => m.OnTimeRate!.Value).ToArray();
        if (onTimeValues.Length > 0)
        {
            sheet.Cell(totalRow, 13).Value = Math.Round(onTimeValues.Average(), 1);
            sheet.Cell(totalRow, 13).Style.NumberFormat.Format = "0.0\"%\"";
        }
        else
        {
            sheet.Cell(totalRow, 13).Value = "—";
        }

        var reworkValues = members.Where(m => m.ReworkRate.HasValue).Select(m => m.ReworkRate!.Value).ToArray();
        if (reworkValues.Length > 0)
        {
            sheet.Cell(totalRow, 14).Value = Math.Round(reworkValues.Average(), 1);
            sheet.Cell(totalRow, 14).Style.NumberFormat.Format = "0.0\"%\"";
        }
        else
        {
            sheet.Cell(totalRow, 14).Value = "—";
        }

        var totalRange = sheet.Range(totalRow, 1, totalRow, colCount);
        totalRange.Style.Font.Bold = true;
        totalRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#EFF6FF");
        totalRange.Style.Border.TopBorder = XLBorderStyleValues.Thin;
        totalRange.Style.Border.TopBorderColor = XLColor.FromHtml("#1D4ED8");
        for (var c = 4; c <= colCount; c++)
        {
            sheet.Cell(totalRow, c).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        }
        sheet.Row(totalRow).Height = 28;

        // Global table styling & print setup
        var tableRange = sheet.Range(headerRow, 1, totalRow, colCount);
        tableRange.Style.Font.FontName = "Calibri";
        tableRange.Style.Font.FontSize = 11;
        tableRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        tableRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        tableRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#CBD5E1");
        tableRange.Style.Border.InsideBorder = XLBorderStyleValues.Hair;
        tableRange.Style.Border.InsideBorderColor = XLColor.FromHtml("#CBD5E1");

        sheet.SheetView.FreezeRows(headerRow);
        sheet.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        sheet.PageSetup.FitToPages(1, 0);
        sheet.PageSetup.SetRowsToRepeatAtTop(headerRow, headerRow);

        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    }
}
