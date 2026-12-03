package com.sidedeck.app.ui

import android.graphics.SurfaceTexture
import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLContext
import android.opengl.EGLDisplay
import android.opengl.EGLSurface
import android.opengl.GLES20
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import android.util.Log
import android.view.Choreographer
import android.view.TextureView
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.RememberObserver
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.compose.LifecycleStartEffect
import com.sidedeck.app.SILK_FRAME_MS
import com.sidedeck.app.shouldRenderSilk
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * Живой фон «шёлк»: медленно переливающиеся складки в 4 цветах обложки (OpenGL ES 2.0 — есть на любом Android).
 * Рисуем в TextureView, а не в SurfaceView: TextureView — обычный View, его можно плавно проявлять (Crossfade).
 * Рисование — на своём потоке (не мешает интерфейсу), не чаще ~30 к/с и только пока трек играет.
 * colors — 4 ARGB; при их смене шёлк перетекает в новые цвета за 1 с.
 * onGlFailed — OpenGL не завёлся (или сломался): вызывается на главном потоке, вместо шёлка покажут обложку.
 */
@Composable
fun SilkBackground(colors: IntArray, playing: Boolean, modifier: Modifier = Modifier, onGlFailed: () -> Unit) {
    // Один рисовальщик на всё время, пока фон на экране (сам освобождается, когда уходит из композиции).
    val renderer = remember { SilkRenderer(colors) }
    // После каждой перекомпозиции передаём свежие значения; рисовальщик сам отбрасывает повторы.
    SideEffect {
        renderer.onFailed = onGlFailed
        renderer.setPlaying(playing)
        renderer.setColors(colors)
    }
    // Приложение на экране (STARTED) — можно рисовать; свернули или погасили экран — стоп.
    LifecycleStartEffect(renderer) {
        renderer.setVisible(true)
        onStopOrDispose { renderer.setVisible(false) }
    }
    AndroidView(
        factory = { ctx -> TextureView(ctx).apply { isOpaque = true; surfaceTextureListener = renderer } },
        modifier = modifier.fillMaxSize(),
    )
}

private const val TAG = "SideDeck"
private const val FADE_NS = 1_000_000_000L // смена цветов — 1 с
// Кадр не раньше, чем через 33 мс минус 2 мс на дрожание отметок кадров: на 60/90/120 Гц это ровно 30 к/с.
private const val MIN_GAP_NS = (SILK_FRAME_MS - 2) * 1_000_000L
private const val MAX_DT_NS = 100_000_000L // время шейдера за один кадр — не больше 0,1 с (без скачков после подвисаний)

private const val VERTEX = """
attribute vec2 aPos;
varying vec2 vUv;
void main() { vUv = aPos * 0.5 + 0.5; gl_Position = vec4(aPos, 0.0, 1.0); }
"""

// Шёлк как ткань: считаем «рельеф» складок (height), по нему — наклон поверхности (нормаль) и освещаем её.
// Свет даёт тени во впадинах (diff) и узкие светлые блики на гребнях (sheen) — именно блики делают ткань шёлком.
// Раньше были только мягкие цветовые волны без света — на экране это выглядело как размытое пятно.
// highp, если видеокарта умеет: uTime растёт часами, а mediump (16 бит) через полчаса давал бы рывки.
private const val FRAGMENT = """
#ifdef GL_FRAGMENT_PRECISION_HIGH
precision highp float;
#else
precision mediump float;
#endif
uniform vec2 uRes; uniform float uTime;
uniform vec3 uC0, uC1, uC2, uC3;
varying vec2 vUv;
float hash(vec2 p) { return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453); }
// Высота ткани в точке. Координаты повёрнуты — складки идут по диагонали, как у висящей ткани,
// и слегка «изгибаются» синусами; три волны разной ширины дают крупные складки и мелкую рябь.
float height(vec2 p, float t) {
    vec2 q = vec2(p.x * 0.8 + p.y * 0.6, -p.x * 0.6 + p.y * 0.8) * 1.4;
    q.x += 0.35 * sin(q.y * 1.6 + t * 1.3) + 0.18 * sin(q.y * 3.1 - t * 0.9);
    q.y += 0.25 * sin(q.x * 0.9 - t * 1.1);
    return sin(q.x * 3.2 + t)
         + 0.45 * sin(q.x * 5.3 + q.y * 1.4 - t * 0.7)
         + 0.35 * sin(q.y * 1.7 + q.x * 0.6 + t * 0.6);
}
void main() {
    vec2 p = vUv * vec2(uRes.x / uRes.y, 1.0);
    float t = uTime * 0.05;
    // Наклон поверхности — разница высот в двух соседних точках (3 вызова height на пиксель).
    float e = 0.004;
    float h = height(p, t);
    float hx = (height(p + vec2(e, 0.0), t) - h) / e;
    float hy = (height(p + vec2(0.0, e), t) - h) / e;
    vec3 n = normalize(vec3(-hx * 0.22, -hy * 0.22, 1.0));
    vec3 L = normalize(vec3(-0.5, 0.6, 0.65));                 // свет сверху слева
    float diff = clamp(dot(n, L), 0.0, 1.0);                    // освещённость склона
    float sheen = pow(max(dot(reflect(-L, n), vec3(0.0, 0.0, 1.0)), 0.0), 9.0); // блик на гребне
    vec3 col = mix(uC1, uC0, smoothstep(-1.2, 1.2, h));        // впадины темнее по цвету, гребни светлее
    col = mix(col, uC2, 0.3 * (0.5 + 0.5 * sin(p.x * 1.3 - p.y * 0.9 + t * 0.7))); // медленный перелив третьим цветом
    col *= 0.5 + 0.9 * diff * diff;
    col += mix(uC3, vec3(1.0), 0.45) * sheen * 0.7;            // блик — светлый оттенок 4-го цвета
    vec2 d = vUv - 0.5; col *= 1.0 - dot(d, d) * 0.6;           // лёгкая виньетка
    col += (hash(gl_FragCoord.xy) - 0.5) / 255.0;               // шум против полос градиента
    gl_FragColor = vec4(col, 1.0);
}
"""

/**
 * Рисовальщик шёлка. Правило потоков: главный поток только ПОСЫЛАЕТ задачи (handler.post), а всё состояние
 * (EGL, флаги, цвета, время) живёт и меняется только на потоке «silk-gl» — поэтому блокировки не нужны.
 * RememberObserver: Compose сам скажет, когда фон ушёл с экрана (onForgotten) — тогда закрываем EGL и поток.
 */
private class SilkRenderer(initial: IntArray) : TextureView.SurfaceTextureListener, Choreographer.FrameCallback, RememberObserver {
    private val thread = HandlerThread("silk-gl").apply { start() }
    private val gl = Handler(thread.looper)
    private val main = Handler(Looper.getMainLooper())

    // ---- главный поток ----
    var onFailed: () -> Unit = {}
    private var released = false
    private var viewW = 0; private var viewH = 0 // размер TextureView — для половинного буфера
    private var recheckHalf = false               // вернулись на экран: проверить размер буфера после пересоздания слоя
    private var lastPlaying: Boolean? = null
    private var lastColors = initial

    // ---- поток silk-gl ----
    private lateinit var choreographer: Choreographer
    private var display: EGLDisplay = EGL14.EGL_NO_DISPLAY
    private var config: EGLConfig? = null
    private var context: EGLContext = EGL14.EGL_NO_CONTEXT
    private var surface: EGLSurface = EGL14.EGL_NO_SURFACE
    private var visible = false
    private var playing = false
    private var needsFirstFrame = false // новая поверхность, новый размер или возврат на экран — нужен кадр даже на паузе
    private var fading = false
    private var fadeStartNs = -1L
    private var frameScheduled = false
    private var lastFrameNs = 0L
    private var timeSec = 0.0           // время шейдера: копится только пока играет (double — без потери точности)
    private val from = FloatArray(12)   // цвета (4 × RGB 0..1): откуда, куда и что нарисовано сейчас
    private val to = FloatArray(12)
    private val cur = FloatArray(12)
    private val tmp = IntArray(1)
    private val size = IntArray(2)
    private var programReady = false
    private var uRes = 0; private var uTime = 0; private val uC = IntArray(4)
    private val gone = CountDownLatch(1) // отпускается, когда EGL закрыт навсегда (teardown)
    // Один треугольник больше экрана закрывает его целиком (лишнее обрежется) — проще двух.
    // Поле, а не переменная: OpenGL читает эти байты при КАЖДОЙ отрисовке, сборщик мусора не должен их забрать.
    private val tri = ByteBuffer.allocateDirect(6 * 4).order(ByteOrder.nativeOrder()).asFloatBuffer()
        .apply { put(floatArrayOf(-1f, -1f, 3f, -1f, -1f, 3f)).position(0) }

    init {
        toFloats(initial, to); to.copyInto(cur)
        gl.post { choreographer = Choreographer.getInstance(); initGl() }
    }

    // ---------- вызовы с главного потока ----------
    /**
     * Видно ли приложение (STARTED). Важно: при сворачивании Android уничтожает только СЛОЙ TextureView
     * (destroyHardwareResources), а SurfaceTexture и наша EGL-поверхность остаются — onSurfaceTextureDestroyed
     * при этом НЕ приходит. При возврате TextureView создаёт слой заново, сам ставит буферу ПОЛНЫЙ размер
     * (getTextureLayer → setDefaultBufferSize(ширина, высота)) и onSurfaceTextureAvailable не зовёт. Поэтому:
     * - новый слой пуст — просим один кадр даже на паузе (needsFirstFrame);
     * - половинный размер восстанавливаем в onSurfaceTextureUpdated (флаг recheckHalf).
     */
    fun setVisible(v: Boolean) {
        if (v) recheckHalf = true
        gl.post { visible = v; if (v) needsFirstFrame = true; kick() }
    }
    fun setPlaying(p: Boolean) {
        if (p == lastPlaying) return
        lastPlaying = p
        gl.post { playing = p; kick() }
    }
    fun setColors(c: IntArray) {
        if (c.contentEquals(lastColors)) return
        lastColors = c
        val copy = c.copyOf() // массив уезжает на другой поток — отдаём свою копию
        gl.post { cur.copyInto(from); toFloats(copy, to); fading = true; fadeStartNs = -1L; kick() }
    }

    override fun onSurfaceTextureAvailable(st: SurfaceTexture, width: Int, height: Int) {
        viewW = width; viewH = height
        halfSize(st, width, height)
        gl.post { attachSurface(st) }
    }
    override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, width: Int, height: Int) {
        viewW = width; viewH = height
        halfSize(st, width, height)
        gl.post { needsFirstFrame = true; kick() }
    }
    /** Буфер вдвое меньше экрана: шёлк мягкий и так, компоновщик растянет бесплатно, а пикселей вчетверо меньше. */
    private fun halfSize(st: SurfaceTexture, w: Int, h: Int) = st.setDefaultBufferSize((w / 2).coerceAtLeast(1), (h / 2).coerceAtLeast(1))
    /**
     * Поверхность уходит — TextureView открепляют от окна (фон убрали с экрана, закрыли приложение;
     * при простом сворачивании этого НЕ происходит, см. setVisible). Ждём, пока поток рисования отпустит её, и только
     * потом возвращаем true («можно освобождать»): иначе поток мог бы рисовать в уже уничтоженный буфер.
     */
    override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
        val done = CountDownLatch(1)
        if (gl.post { detachSurface(); done.countDown() }) done.await(500, TimeUnit.MILLISECONDS)
        else gone.await(500, TimeUnit.MILLISECONDS) // поток уже закрывается — ждём, пока он закроет EGL
        return true
    }
    /**
     * Компоновщик забрал наш кадр (главный поток, внутри TextureView.draw — уже ПОСЛЕ пересоздания слоя).
     * Первый кадр после возврата на экран мог быть полноразмерным: возвращаем половинный буфер и просим ещё
     * один кадр — уже в нём. Дальше флаг снят, на каждом кадре здесь ничего не делается.
     */
    override fun onSurfaceTextureUpdated(st: SurfaceTexture) {
        if (!recheckHalf || viewW == 0) return
        recheckHalf = false
        halfSize(st, viewW, viewH)
        gl.post { needsFirstFrame = true; kick() } // одна задача на возврат — не в цикле кадров
    }

    override fun onRemembered() = Unit
    override fun onForgotten() = release()
    override fun onAbandoned() = release()
    private fun release() {
        if (released) return
        released = true
        gl.post { teardown() }
        thread.quitSafely() // уже посланные задачи (включая teardown) выполнятся, новые — нет
    }

    // ---------- поток silk-gl ----------
    private fun initGl() {
        display = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
        val ver = IntArray(2)
        if (display == EGL14.EGL_NO_DISPLAY || !EGL14.eglInitialize(display, ver, 0, ver, 1)) return fail("eglInitialize")
        val attrs = intArrayOf(
            EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8, EGL14.EGL_ALPHA_SIZE, 8,
            EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT, EGL14.EGL_SURFACE_TYPE, EGL14.EGL_WINDOW_BIT, EGL14.EGL_NONE,
        )
        val configs = arrayOfNulls<EGLConfig>(1)
        val n = IntArray(1)
        if (!EGL14.eglChooseConfig(display, attrs, 0, configs, 0, 1, n, 0) || n[0] < 1) return fail("eglChooseConfig")
        config = configs[0]
        val ctxAttrs = intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE)
        context = EGL14.eglCreateContext(display, config, EGL14.EGL_NO_CONTEXT, ctxAttrs, 0)
        if (context == EGL14.EGL_NO_CONTEXT) return fail("eglCreateContext")
    }

    private fun attachSurface(st: SurfaceTexture) {
        if (context == EGL14.EGL_NO_CONTEXT) return
        detachSurface()
        surface = EGL14.eglCreateWindowSurface(display, config, st, intArrayOf(EGL14.EGL_NONE), 0)
        if (surface == EGL14.EGL_NO_SURFACE) return fail("eglCreateWindowSurface")
        if (!EGL14.eglMakeCurrent(display, surface, surface, context)) return fail("eglMakeCurrent")
        // Программу собираем один раз: контекст (и всё в нём) переживает смену поверхностей.
        if (!programReady && !buildProgram()) return
        needsFirstFrame = true
        kick()
    }

    /** Отпустить EGL-поверхность (контекст держим — новая придёт, если TextureView снова прикрепят к окну). */
    private fun detachSurface() {
        choreographer.removeFrameCallback(this)
        frameScheduled = false
        lastFrameNs = 0L
        if (surface == EGL14.EGL_NO_SURFACE) return
        EGL14.eglMakeCurrent(display, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
        EGL14.eglDestroySurface(display, surface)
        surface = EGL14.EGL_NO_SURFACE
    }

    private fun buildProgram(): Boolean {
        val vs = compile(GLES20.GL_VERTEX_SHADER, VERTEX) ?: return false
        val fs = compile(GLES20.GL_FRAGMENT_SHADER, FRAGMENT) ?: return false
        val prog = GLES20.glCreateProgram()
        GLES20.glAttachShader(prog, vs); GLES20.glAttachShader(prog, fs)
        GLES20.glBindAttribLocation(prog, 0, "aPos")
        GLES20.glLinkProgram(prog)
        GLES20.glGetProgramiv(prog, GLES20.GL_LINK_STATUS, tmp, 0)
        if (tmp[0] == 0) { fail("link: " + GLES20.glGetProgramInfoLog(prog), gl = true); return false }
        GLES20.glUseProgram(prog) // программа одна — включаем один раз
        uRes = GLES20.glGetUniformLocation(prog, "uRes")
        uTime = GLES20.glGetUniformLocation(prog, "uTime")
        for (i in 0 until 4) uC[i] = GLES20.glGetUniformLocation(prog, "uC$i")
        GLES20.glEnableVertexAttribArray(0)
        GLES20.glVertexAttribPointer(0, 2, GLES20.GL_FLOAT, false, 0, tri)
        val err = GLES20.glGetError()
        if (err != GLES20.GL_NO_ERROR) { fail("uniform/attrib", gl = true, glErr = err); return false }
        programReady = true
        return true
    }

    private fun compile(type: Int, src: String): Int? {
        val sh = GLES20.glCreateShader(type)
        GLES20.glShaderSource(sh, src)
        GLES20.glCompileShader(sh)
        GLES20.glGetShaderiv(sh, GLES20.GL_COMPILE_STATUS, tmp, 0)
        if (tmp[0] != 0) return sh
        fail("shader: " + GLES20.glGetShaderInfoLog(sh), gl = true)
        return null
    }

    /** Запланировать кадр, если сейчас есть право рисовать (см. shouldRenderSilk). Иначе цикл просто засыпает. */
    private fun kick() {
        if (frameScheduled || !::choreographer.isInitialized) return
        if (!shouldRenderSilk(visible, surface != EGL14.EGL_NO_SURFACE, playing, needsFirstFrame || fading)) {
            lastFrameNs = 0L // цикл засыпает: после пробуждения время пойдёт с нуля, без скачка
            return
        }
        frameScheduled = true
        choreographer.postFrameCallback(this)
    }

    override fun doFrame(frameTimeNanos: Long) {
        frameScheduled = false
        if (!shouldRenderSilk(visible, surface != EGL14.EGL_NO_SURFACE, playing, needsFirstFrame || fading)) {
            lastFrameNs = 0L // цикл встал: следующий кадр начнёт отсчёт заново, без скачка времени
            return
        }
        if (lastFrameNs != 0L && frameTimeNanos - lastFrameNs < MIN_GAP_NS) { kick(); return } // рано: ≤30 к/с
        val dt = if (lastFrameNs == 0L) 0L else (frameTimeNanos - lastFrameNs).coerceAtMost(MAX_DT_NS)
        lastFrameNs = frameTimeNanos
        if (playing) timeSec += dt / 1e9 // на паузе время стоит — картинка замирает
        if (fading) {
            if (fadeStartNs < 0) fadeStartNs = frameTimeNanos
            val k = ((frameTimeNanos - fadeStartNs).toFloat() / FADE_NS).coerceAtMost(1f)
            for (i in 0 until 12) cur[i] = from[i] + (to[i] - from[i]) * k // линейно в RGB
            if (k >= 1f) fading = false
        }
        draw()
        if (surface == EGL14.EGL_NO_SURFACE) return // draw() упал и всё закрыл
        needsFirstFrame = false
        kick()
    }

    private fun draw() {
        EGL14.eglQuerySurface(display, surface, EGL14.EGL_WIDTH, size, 0)
        EGL14.eglQuerySurface(display, surface, EGL14.EGL_HEIGHT, size, 1)
        val w = size[0].coerceAtLeast(1); val h = size[1].coerceAtLeast(1)
        GLES20.glViewport(0, 0, w, h)
        GLES20.glUniform2f(uRes, w.toFloat(), h.toFloat())
        GLES20.glUniform1f(uTime, timeSec.toFloat())
        for (i in 0 until 4) GLES20.glUniform3f(uC[i], cur[i * 3], cur[i * 3 + 1], cur[i * 3 + 2])
        GLES20.glDrawArrays(GLES20.GL_TRIANGLES, 0, 3)
        if (!EGL14.eglSwapBuffers(display, surface)) fail("eglSwapBuffers")
    }

    /**
     * Любая ошибка OpenGL: пишем в лог, закрываем всё и просим интерфейс показать обычную обложку.
     * gl = true — сбой самого OpenGL ES (шейдер, программа): тогда к тексту (там уже журнал компилятора)
     * добавляем код glGetError (или уже прочитанный glErr — второй вызов glGetError вернул бы 0).
     * Иначе — сбой EGL (окно, контекст): там полезен код eglGetError.
     * Если шёлк не заработает на телефоне, эта строка в logcat — единственная подсказка, почему.
     */
    private fun fail(what: String, gl: Boolean = false, glErr: Int = if (gl) GLES20.glGetError() else 0) {
        val code = if (gl) "GL 0x${Integer.toHexString(glErr)}" else "EGL 0x${Integer.toHexString(EGL14.eglGetError())}"
        Log.e(TAG, "Шёлк: OpenGL не работает ($what, $code)")
        teardown()
        thread.quitSafely()
        main.post { if (!released) onFailed() }
    }

    private fun teardown() {
        if (::choreographer.isInitialized) detachSurface()
        if (display != EGL14.EGL_NO_DISPLAY) {
            if (context != EGL14.EGL_NO_CONTEXT) EGL14.eglDestroyContext(display, context)
            context = EGL14.EGL_NO_CONTEXT
            EGL14.eglReleaseThread()
            EGL14.eglTerminate(display) // у Android счётчик: системный EGL интерфейса это не закроет
            display = EGL14.EGL_NO_DISPLAY
        }
        gone.countDown()
    }

    private fun toFloats(c: IntArray, out: FloatArray) {
        for (i in 0 until 4) {
            out[i * 3] = ((c[i] shr 16) and 0xFF) / 255f
            out[i * 3 + 1] = ((c[i] shr 8) and 0xFF) / 255f
            out[i * 3 + 2] = (c[i] and 0xFF) / 255f
        }
    }
}
