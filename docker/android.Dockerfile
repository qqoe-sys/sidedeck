# Сборка APK без Android Studio.
#   docker build -f docker/android.Dockerfile -t sidedeck-apk .
#   docker run --rm -v "${PWD}/out:/out" sidedeck-apk
# Debug APK окажется в папке out/.
#
# Windows-часть (SideDeck.exe) в Docker не собирается и не работает:
# ей нужны датчики, окна и медиа Windows. Её собирает GitHub Actions на windows-latest
# или `dotnet publish` у тебя на ПК.

FROM eclipse-temurin:17-jdk-jammy

ENV ANDROID_HOME=/opt/android-sdk
ENV PATH=$PATH:$ANDROID_HOME/cmdline-tools/latest/bin:$ANDROID_HOME/platform-tools

RUN apt-get update && apt-get install -y --no-install-recommends unzip curl && rm -rf /var/lib/apt/lists/*

# Android command-line tools (официальный архив Google)
ARG CMDLINE_TOOLS=commandlinetools-linux-13114758_latest.zip
RUN mkdir -p $ANDROID_HOME/cmdline-tools \
 && curl -fsSL https://dl.google.com/android/repository/$CMDLINE_TOOLS -o /tmp/tools.zip \
 && unzip -q /tmp/tools.zip -d $ANDROID_HOME/cmdline-tools \
 && mv $ANDROID_HOME/cmdline-tools/cmdline-tools $ANDROID_HOME/cmdline-tools/latest \
 && rm /tmp/tools.zip \
 && yes | sdkmanager --licenses > /dev/null \
 && sdkmanager "platforms;android-36" "build-tools;36.0.0"

WORKDIR /src
COPY android/gradlew android/gradle.properties android/settings.gradle.kts android/build.gradle.kts ./
COPY android/gradle/ ./gradle/
COPY android/licenses/ ./licenses/
COPY android/app/build.gradle.kts android/app/proguard-rules.pro ./app/
COPY android/app/src/ ./app/src/
RUN chmod +x gradlew && ./gradlew --no-daemon :app:assembleDebug

CMD ["sh", "-c", "mkdir -p /out && cp app/build/outputs/apk/debug/*.apk /out/ && ls -la /out"]
