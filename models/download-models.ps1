# 下载 ONNX 模型到 models/（模型不入库）
# 用法：pwsh -File models/download-models.ps1
$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot

# 人脸检测 YuNet（OpenCV Zoo）
$yunet = Join-Path $dir 'face_detection_yunet_2023mar.onnx'
if (-not (Test-Path $yunet)) {
    Write-Host '下载 YuNet ...'
    Invoke-WebRequest -Uri 'https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx' -OutFile $yunet
}

# 人脸识别 w600k_mbf（仅限非商业研究用途，见 README「非商业」）
$rec = Join-Path $dir 'w600k_mbf.onnx'
if (-not (Test-Path $rec)) {
    Write-Warning 'w600k_mbf 需从 InsightFace model zoo 手动获取（许可限制，脚本不自动下载）。'
    Write-Warning "期望路径：$rec"
}

Get-ChildItem $dir -Filter *.onnx | Select-Object Name, Length
