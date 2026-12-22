# 合成相机回放

两份 H.264 文件各四帧。红色使用 High profile，蓝色使用 Constrained Baseline。每段以关键帧起播，其余三帧为预测帧。图像由 FFmpeg 的纯色滤镜生成。

```powershell
ffmpeg -f lavfi -i 'color=red:s=160x90:r=10:d=0.4' -c:v libx264 -preset ultrafast -tune zerolatency -profile:v high -pix_fmt yuv420p -x264-params 'aud=1:keyint=20:bframes=0:8x8dct=1' -f h264 red.h264
ffmpeg -f lavfi -i 'color=blue:s=160x90:r=10:d=0.4' -c:v libx264 -preset ultrafast -tune zerolatency -pix_fmt yuv420p -x264-params 'aud=1:keyint=20:bframes=0' -f h264 blue.h264
```

`probe.woff` 是用 fontTools 合成的单字形测试字体，只有一个三角形轮廓和空的 `.notdef`。浏览器回放截断并恢复此文件，以核对已声明的本地字体损坏回退。
