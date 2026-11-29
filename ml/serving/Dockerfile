FROM python:3.13-slim
ENV PYTHONUNBUFFERED=1
WORKDIR /srv
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY app ./app
COPY model ./model
# file chép từ máy khác có thể chỉ chủ sở hữu đọc được; user 10001 cần đọc
RUN chmod -R a+rX /srv
USER 10001
EXPOSE 8000
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --start-interval=1s \
  CMD python -c "import urllib.request as u; u.urlopen('http://127.0.0.1:8000/health', timeout=3)"
# 2 worker cho máy 2 vCPU; quá 128 kết nối mỗi worker thì trả 503 thay vì phình RAM
CMD ["uvicorn", "app.main:create_app", "--factory", "--host", "0.0.0.0", "--port", "8000", "--workers", "2", "--limit-concurrency", "128", "--timeout-keep-alive", "75", "--no-server-header"]
