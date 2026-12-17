FROM python:3.12-slim

ENV PYTHONUNBUFFERED=1 \
    PYTHONDONTWRITEBYTECODE=1

WORKDIR /app

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY comun ./comun
COPY edge ./edge
COPY api ./api
COPY pruebas ./pruebas

# El comando real lo define docker-compose (edge o api).
CMD ["python", "-m", "edge"]
