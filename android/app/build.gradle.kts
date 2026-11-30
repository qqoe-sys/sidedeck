import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

// Ключ подписи релизного APK лежит ВНЕ репозитория (например %USERPROFILE%\.sidedeck-keys\sidedeck-release.jks),
// а путь и пароли — в android/keystore.properties (файл в .gitignore):
// storeFile, storePassword, keyAlias, keyPassword. Шаблон — android/keystore.properties.example.
// -Pkeystore.path=... — необязательный путь к другому файлу (нужен только для проверок на заглушках)
val keystoreFile = (findProperty("keystore.path") as String?)?.let { file(it) }
    ?: rootProject.file("keystore.properties")
val keystoreProps = Properties().apply {
    if (keystoreFile.exists()) keystoreFile.inputStream().use { load(it) }
}

android {
    namespace = "com.sidedeck.app"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.sidedeck.app"
        minSdk = 24          // Android 7 — чтобы завёлся и старый телефон
        targetSdk = 36
        versionCode = 28
        versionName = "0.10.0"
    }

    // Подпись создаём только если файл настроек есть: так debug-сборка и синхронизация Gradle
    // работают и без ключа. Релиз без ключа блокируется проверкой ниже (внизу файла).
    signingConfigs {
        if (keystoreFile.exists()) {
            create("release") {
                // не зовём file(null): неполный файл ловит проверка перед релизом (внизу), а не конфигурация
                storeFile = keystoreProps.getProperty("storeFile")?.let { file(it) }
                storePassword = keystoreProps.getProperty("storePassword")
                keyAlias = keystoreProps.getProperty("keyAlias")
                keyPassword = keystoreProps.getProperty("keyPassword")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true    // меньше APK и быстрее на слабом телефоне
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            // null, если keystore.properties нет — тогда сборку остановит проверка внизу файла
            signingConfig = signingConfigs.findByName("release")
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    buildFeatures { compose = true }
    sourceSets.named("main") { assets.srcDir(rootProject.file("licenses")) }
}

kotlin {
    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
}

dependencies {
    val bom = platform("androidx.compose:compose-bom:2025.08.00")
    implementation(bom)
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material3:material3")
    // Векторные иконки (Material Rounded). Неиспользуемые R8 выкинет из APK.
    implementation("androidx.compose.material:material-icons-extended")
    implementation("androidx.activity:activity-compose:1.10.1")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.9.2")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.9.2")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    // Акцентный цвет из обложки (Apache 2.0)
    implementation("androidx.palette:palette-ktx:1.0.0")
    debugImplementation("androidx.compose.ui:ui-tooling")
    // JVM-тесты чистой логики (без эмулятора)
    testImplementation("junit:junit:4.13.2")
}

// Проверка перед релизом: как только в графе задач :app есть релизная сборка/подпись (assemble/bundle/
// package/sign/install ... Release), проверяем ключ ДО начала выполнения — до компиляции, а не после.
// Debug и синхронизация Gradle сюда не попадают. Проверяем: файл есть, 4 ключа непустые, jks существует.
gradle.taskGraph.whenReady {
    val release = Regex("^(assemble|bundle|package|sign|install).*Release.*")
    if (allTasks.none { it.project == project && release.matches(it.name) }) return@whenReady
    if (!keystoreFile.exists()) {
        throw GradleException("Настройте android/keystore.properties по шаблону android/keystore.properties.example")
    }
    for (key in listOf("storeFile", "storePassword", "keyAlias", "keyPassword")) {
        if (keystoreProps.getProperty(key).isNullOrBlank()) {
            throw GradleException("В keystore.properties не задан «$key» (шаблон — android/keystore.properties.example)")
        }
    }
    val jks = file(keystoreProps.getProperty("storeFile"))
    if (!jks.exists()) {
        throw GradleException("Файл ключа из storeFile не найден: ${jks.path}")
    }
}
