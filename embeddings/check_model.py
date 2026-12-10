"""Real-model quality and CPU smoke check. No messenger/user data is read."""
import argparse
import json
import os
from pathlib import Path
import time

PAIRS = [
    ('Когда нужно сдать работу?', 'Дедлайн курсового проекта — в пятницу до 18:00.'),
    ('Во сколько встречаемся?', 'Собираемся завтра у метро ровно в полдень.'),
    ('Где находится аудитория?', 'Лекция пройдёт в кабинете 305 на третьем этаже второго корпуса.'),
    ('Как подключиться к базе?', 'Для соединения с PostgreSQL укажи localhost, порт 5432 и пользователя student.'),
    ('Что купить к ужину?', 'Возьми в магазине картошку, курицу и помидоры.'),
    ('Куда отправлять домашку?', 'Решения заданий загружайте в электронный курс на Moodle.'),
    ('Почему не запускается приложение?', 'При старте программа падает: отсутствует библиотека messenger_secret.dll.'),
    ('Как добраться до университета?', 'Едешь на автобусе 37 до остановки Студенческая, потом пять минут пешком.'),
    ('Кто будет делать интерфейс?', 'За дизайн экранов и вёрстку отвечает Маша.'),
    ('Когда вернут деньги?', 'Возврат оплаты поступит на карту в течение трёх рабочих дней.'),
    ('Какой пароль от вайфая?', 'Для беспроводной сети Guest используйте код доступа university2026.'),
    ('Нужно ли брать ноутбук?', 'На практическом занятии потребуется собственный компьютер с установленной IDE.'),
    ('Сколько стоит поездка?', 'Билет на электричку в одну сторону обойдётся в 240 рублей.'),
    ('Когда будет зачёт?', 'Итоговая аттестация по математике назначена на 22 декабря.'),
    ('Где лежат фотографии?', 'Снимки с праздника загрузил в общую папку на диске.'),
    ('Как запустить тесты?', 'Проверки бэкенда выполняются командой dotnet run --project tests/BackendChecks.'),
    ('Почему нет звука?', 'В настройках вывода выбран монитор вместо наушников.'),
    ('Что почитать про нейросети?', 'Посоветую учебник Гудфеллоу по глубокому обучению.'),
    ('Кому писать по поводу общежития?', 'Заселением студентов занимается комендант Анна Петровна.'),
    ('Когда закроют библиотеку?', 'Сегодня выдача книг работает до восьми вечера.'),
    ('Сколько человек в команде?', 'Нас четверо: я, Дима, Оля и Сергей.'),
    ('Почему запрос возвращает ошибку?', 'Сервер отвечает 401, потому что истёк токен авторизации.'),
    ('Как отменить подписку?', 'Открой личный кабинет, раздел платежей и отключи автоматическое продление.'),
    ('Нужно ли распечатывать документ?', 'Заявление принимают только на бумаге с вашей подписью.'),
    ('Кто заберёт посылку?', 'В пункт выдачи после работы зайдёт Андрей.'),
    ('Где можно поесть?', 'На первом этаже корпуса открылась столовая, там есть комплексные обеды.'),
    ('Почему сообщения не приходят?', 'Соединение WebSocket оборвалось, клиенту требуется переподключение.'),
    ('Как восстановить удалённые файлы?', 'Проверь корзину или восстанови данные из вчерашней резервной копии.'),
    ('Когда вылетаем?', 'Самолёт отправляется из Внуково в субботу в 07:40.'),
    ('Чем оценят проект?', 'На защите учитывают работоспособность, качество кода и ответы на вопросы комиссии.'),
]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--cache', required=True)
    parser.add_argument('--out', required=True)
    parser.add_argument('--weights', default='onnx/model_qint8_avx512_vnni.onnx')
    args = parser.parse_args()
    os.environ['HF_HOME'] = str(Path(args.cache).resolve())
    from server import Encoder, MODEL_KEY
    import numpy as np
    started = time.monotonic()
    encoder = Encoder(args.weights)
    load_time = time.monotonic() - started
    documents = []
    for start in range(0, len(PAIRS), 8):
        documents.extend(encoder.encode([text for _, text in PAIRS[start:start + 8]], 'passage')['items'])
    vectors = np.asarray([item['vector'] for item in documents])
    top1 = top5 = top20 = 0
    reciprocal_ranks = []
    timings = []
    failures = []
    for i, (query, text) in enumerate(PAIRS):
        started = time.monotonic()
        vector = np.asarray(encoder.encode([query], 'query')['items'][0]['vector'])
        timings.append(time.monotonic() - started)
        scores = vectors @ vector
        ranking = np.argsort(-scores)
        top1 += int(ranking[0] == i)
        top5 += int(i in ranking[:5])
        top20 += int(i in ranking[:20])
        reciprocal_ranks.append(1 / (int(np.where(ranking == i)[0][0]) + 1))
        if ranking[0] != i:
            failures.append({'query': query, 'expected': text, 'first': PAIRS[int(ranking[0])][1], 'expected_score': float(scores[i])})
    long_text = 'Обсуждаем погоду и прогулки по парку. ' * 100 + ' Экзамен по физике перенесли на 19 января.'
    chunks = encoder.encode([long_text], 'passage')['items']
    assert len(chunks) > 1, 'Long messages were truncated instead of chunked'
    report = {'model': MODEL_KEY, 'weights': args.weights, 'queries': len(PAIRS), 'top1': top1 / len(PAIRS), 'top5': top5 / len(PAIRS),
              'top20': top20 / len(PAIRS), 'mrr': sum(reciprocal_ranks) / len(PAIRS),
              'load_seconds': load_time, 'mean_query_seconds': sum(timings) / len(timings), 'long_message_chunks': len(chunks), 'failures': failures}
    Path(args.out).write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    print(json.dumps({key: value for key, value in report.items() if key != 'failures'}), flush=True)
    # This is retrieval of up to 20 messages, not a single-answer chatbot.
    # Preserve the unchanged question set and report top1 separately, including its limitations.
    assert report['top5'] >= .9 and report['top20'] == 1, 'Russian retrieval quality gate failed'


if __name__ == '__main__':
    main()
