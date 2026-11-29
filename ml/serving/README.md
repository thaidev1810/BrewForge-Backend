# BrewForge model API

Phục vụ model dự báo của BrewForge trên một server riêng. Backend chỉ gọi HTTP.

> Model được huấn luyện trên **doanh số mô phỏng** (công thức Phê La là thật). Con số trả về dùng để chạy thử
> hệ thống, chưa phải dự báo cho quán thật.

## Deploy (Ubuntu/Debian, 2 GB RAM, 2 vCPU)

1. Cài Docker Engine kèm plugin compose: https://docs.docker.com/engine/install/
2. Từ thư mục gốc dự án, chép `ml/serving` lên server (không cần phần còn lại của `ml`):

       rsync -av --exclude .env --exclude __pycache__ ml/serving/ user@SERVER:~/brewforge-model/

3. Trên server:

       cd ~/brewforge-model && ./deploy.sh

   Lần đầu script tạo `.env` chứa API key ngẫu nhiên, build, chạy và gọi thử.

4. **Để backend ở máy khác gọi được:** trỏ một tên miền (bản ghi A) về IP server, mở cổng 80 và 443,
   điền `DOMAIN=model.example.com` vào `.env`, chạy lại `./deploy.sh`. Caddy tự xin chứng chỉ HTTPS.
   Cổng 8000 chỉ mở trong server; đừng mở nó ra ngoài vì API key sẽ đi qua HTTP không mã hóa.

**Chưa có tên miền:** điền `PUBLIC_IP=<IP server>` vào `.env` (để `DOMAIN` trống) rồi `./deploy.sh`. API chạy
HTTPS bằng chứng chỉ tự ký trên cổng `IP_PORT` (mặc định 80, nên địa chỉ là `https://IP:80`). Backend đặt
`ModelApi:BaseUrl`, `ModelApi:Key` và `ModelApi:CertificateSha256` (script in ra vân tay). Thư mục `certs/`
chứa khóa riêng: không commit; xóa nó đi thì phải cập nhật vân tay ở backend.

Lệnh hay dùng: `docker compose logs -f api`, `docker compose ps`, `docker compose --profile https down`.

## API

Mọi đường dẫn trừ `/health` cần header `X-API-Key`. Mỗi request tối đa 1000 dòng và 1 MB.

| Đường dẫn | Việc | Trường chính mỗi dòng |
|---|---|---|
| `GET /health` | kiểm tra sống | |
| `GET /v1/models` | phiên bản, chỉ số, dải đầu vào | |
| `POST /v1/demand` | số ly/ngày | `recipeCode`, `branchCode`, `date` hoặc `isWeekend`; nên gửi `baseDemand` |
| `POST /v1/spoilage` | % hao hụt | `branchCode`, `ingredients` (hoặc `recipeCode`, `minShelfLifeHours`) |
| `POST /v1/cashflow` | dòng tiền ròng (phép kế toán) | `revenueVnd`, `cogsVnd`, `wasteVnd`, `laborVnd`, `branchCode` |

    curl https://model.example.com/v1/spoilage -H "X-API-Key: $KEY" -H "Content-Type: application/json" \
      -d '{"items":[{"branchCode":"B01","ingredients":[{"code":"ING-PL-TRA-VAI","shelfLifeHours":120},{"code":"ING-ICE","shelfLifeHours":2}]}]}'

`/v1/cashflow`: nếu không gửi `fixedOverheadVnd`, server lấy chi phí cố định **một ngày** của chi nhánh (B01 đến B03,
số giả định). Số liệu theo tuần hoặc tháng thì phải tự gửi trường này cho đúng kỳ.

Phản hồi: `{"modelVersion", "simulatedTrainingData": true, "results": [{"index", "ok", ..., "warnings"}]}`.
Một dòng thiếu dữ liệu chỉ làm dòng đó `ok: false` kèm `error`. Giá trị ngoài dải được kẹp lại và ghi vào `warnings`.

Mã trạng thái: 401 sai key, 413 body quá lớn, 422 sai kiểu dữ liệu, 503 server bận (thử lại sau vài giây).

## Backend .NET

Backend đã gọi API này (`BrewForge.Infrastructure/Forecasting/RemoteForecastModel.cs`). Cấu hình:

    "ModelApi": { "BaseUrl": "https://<IP>:80", "Key": "<MODEL_API_KEY>", "CertificateSha256": "<vân tay>", "TimeoutSeconds": 5 }

- Hao hụt: gọi một lần cho các cặp (chi nhánh, món) trong kỳ, đá và nước bị loại.
- Nhu cầu: chỉ dùng khi database chưa có doanh số. Dự báo 30 ngày vẫn tính từ trung bình lịch sử.
- Dòng tiền: phép kế toán trong backend.
- API không trả lời thì backend dùng ước lượng có sẵn và nghỉ gọi 30 giây. Khi API được dùng, `modelName` của
  trang tổng quan tài chính có đuôi `+ Model API <phiên bản>`, log có dòng `Model server v1/spoilage: ...`.

`csharp/BrewForgeModelClient.cs` là client độc lập cho dự án khác; backend không dùng file này.

## Cập nhật model

    pip install scikit-learn==1.9.1 numpy pandas
    python ml/serving/tools/export_bundle.py        # chạy trên máy dev, ghi ml/serving/model/bundle.json

Chép lại `serving` lên server rồi `./deploy.sh`. Khi khởi động, API so kết quả với 400 mẫu đối chứng trong
bundle; lệch là không chạy. Khi có doanh số thật, cần thay phần sinh dữ liệu trong `export_bundle.py`.

## Chất lượng model (so với bộ mô phỏng)

| | Nhu cầu | Hao hụt |
|---|---|---|
| R² trên tập test Phê La (trần) | 0,905 (0,905) | 0,812 (0,843) |
| RMSE trên tập test Phê La (trần) | 2,64 (2,64) ly | 0,091 (0,083) điểm % |
| Sai số trung bình trên dải rộng: bản này | 0,06 ly | 0,08 điểm % |
| Sai số trung bình trên dải rộng: chỉ train bằng Phê La | 0,99 ly | 0,45 điểm % |

Bản triển khai đổi một ít độ khớp hao hụt trên tập Phê La lấy việc không bị lệch xa khi gặp đầu vào mới.

## Kiểm thử và đo tải

    pip install -r requirements-dev.txt && python -m pytest -q      # chạy trong thư mục serving
    MODEL_API_KEY=... python tools/bench.py http://127.0.0.1:8000

Đo trong môi trường thử 2 vCPU (máy phát tải chạy chung CPU, không phải server của bạn):

| Tình huống | Thông lượng | Độ trễ giữa (p50) |
|---|---|---|
| nhu cầu, 1 dòng/request, 16 luồng | khoảng 680 request/giây | 11 ms (p95 79 ms) |
| hao hụt, 1 dòng/request, 16 luồng | khoảng 650 request/giây | 12 ms (p95 82 ms) |
| 100 dòng/request, 8 luồng | khoảng 22.000 dòng/giây | 39 ms |
| 1000 dòng/request, 2 luồng | khoảng 15.000 dòng/giây | 129 ms |
| 1000 dòng/request, 16 luồng | khoảng 29.000 dòng/giây | 616 ms (p95 992 ms) |

RAM: khoảng 100 MB lúc rảnh, 130 MB sau đo tải, cao nhất 313 MB khi dồn 64 request lớn nhất. Giới hạn container 768 MB.
