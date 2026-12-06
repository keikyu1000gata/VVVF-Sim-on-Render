FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/sdk:10.0 AS build
RUN apt-get update && apt-get install -y --no-install-recommends g++ && rm -rf /var/lib/apt/lists/*
WORKDIR /src

COPY . .
RUN dotnet restore VvvfSimulator.Web/VvvfSimulator.Web.csproj
RUN dotnet publish VvvfSimulator.Web/VvvfSimulator.Web.csproj -c Release -o /app/publish
RUN g++ -O3 -shared -fPIC -std=c++17 -include cstdint -D"__declspec(x)=" \
    AudioFilter/AudioFFT.cpp \
    AudioFilter/FFTConvolver.cpp \
    AudioFilter/TwoStageFFTConvolver.cpp \
    AudioFilter/Utilities.cpp \
    -o /app/publish/libAudioFilter.so

FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENV PORT=10000
EXPOSE 10000
ENTRYPOINT ["dotnet", "VvvfSimulator.Web.dll"]
