Picture files for the face k6 scripts. They are NOT committed (binary, and real-model runs use real consenting staff pictures).
Make the synthetic set with `powershell -NoProfile -File loadtest/face/tools/make_assets.ps1`:
frame1..frame5.jpg (480x640, q80) and poison.jpg (valid header, undecodable body).
All frames of one submit must stay <= 1,048,576 bytes together (FaceBodyLimits.FramesTotalBytes); the scripts send FRAMES=3 (default) to 5.
