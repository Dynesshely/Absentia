# 下载 ONNX 模型到 models/（模型不入库，见 .gitignore）
# 用法：pwsh -File models/download-models.ps1
#
# 注意：CI 与本地完整构建用的是 tools/fetch-models.ps1（带 SHA256 校验），
# 本脚本是给手工搭建开发环境用的简化版，两者下载的是同一组模型。

$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot

$models = @(
    @{
        Name = 'face_detection_yunet_2023mar.onnx'
        Url  = 'https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx'
        Desc = 'YuNet 人脸检测（MIT）'
    },
    @{
        Name = 'face_recognition_sface_2021dec.onnx'
        Url  = 'https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx'
        Desc = 'SFace 人脸识别（Apache-2.0）'
    }
)

foreach ($m in $models) {
    $dest = Join-Path $dir $m.Name
    if (Test-Path $dest) {
        Write-Host ("已存在，跳过：" + $m.Name)
        continue
    }
    Write-Host ("下载 " + $m.Desc + " → " + $m.Name)
    Invoke-WebRequest -Uri $m.Url -OutFile $dest
}

Get-ChildItem $dir -Filter *.onnx | Select-Object Name, Length
