# Chữ ký số bị mất khi in PDF — nguyên nhân và phương án (2026-12-07)

## Triệu chứng

PDF có chữ ký tay scan (appearance dạng XObject/annotation) in ra **mất chữ ký** khi đi
đường GDI raster (PDF → `Windows.Data.Pdf` render từng trang ở 300 dpi → `PrintDocument`).
Mở cùng file trong Edge/Adobe rồi in tay thì chữ ký **vẫn còn**.

## Nguyên nhân thật

`Windows.Data.Pdf` (`PdfPage.RenderToStreamAsync`) chỉ vẽ **một** appearance chữ ký mỗi trang —
appearance đầu tiên trong mảng `/Annots` của trang. Các appearance còn lại bị bỏ qua và **không
có API nào** trong WinRT để bật vẽ tất cả. Đây là giới hạn của API, không phải lỗi cấu hình.

Bằng chứng đo:

- Hai file thật có chữ ký: file tạo bằng iText (object stream + incremental update) → mất;
  file lưu lại bằng công cụ khác (rewrite toàn bộ) → hiện đủ. Khác biệt nằm ở cách annotation
  được serialize, không phải ở độ đậm mực.
- Mọi cách "ghi lại file rồi in" đều hết lỗi trên file iText, tức đường raster không phải
  thủ phạm duy nhất.

### Chẩn đoán sai đã loại bỏ

Giả thuyết ban đầu "mực chữ ký luma ~171 bị driver đen-trắng ngưỡng hoá quanh 128" là **SAI**.
Một bản thử gamma 2.2 (`MonoContrastGamma` + `SetGamma` trong `GdiPrintEngine`) đã được viết,
đo, rồi **revert 2026-12-14**: nó làm tối toàn trang PDF trên máy đen-trắng mà không lấy lại
được chữ ký, vì chữ ký chưa từng được vẽ vào ảnh raster.

## Phương án đã kiểm chứng (chưa triển khai)

Dùng PDFium (bản trong LibreOffice: `pdfiumlo.dll`, Cdecl) thay `Windows.Data.Pdf` để render:

- cần `FPDF_InitLibrary` + `FPDFDOC_InitFormFillEnvironment` (form-fill env là điều kiện để
  PDFium vẽ đủ appearance annotation), rồi `FPDF_FFLDraw` thay `FPDF_RenderPageBitmap`.
- đo trên cả 2 file thật: vẽ đúng **5,25%** diện tích chữ ký trên trang (khớp bản in tay).

## Vì sao chưa sửa

Thêm nhánh PDFium là **đổi kiến trúc engine**: máy không có LibreOffice thì phải có đường lùi
về `Windows.Data.Pdf` (vẫn mất chữ ký), kèm quản lý lifetime native library và test riêng.
Quyết định 2026-12-07: tài liệu hoá, không sửa — chờ một yêu cầu thật từ người dùng.

## Tham chiếu

- `src/Printonator.Spool/Printing/WindowsPdfRasterizer.cs:135-178` (vòng render từng trang).
- `.agents-workflow/backlog.md` 2026-12-07 (mục còn mở, kèm số đo PDFium).
